using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using Osmium.Core.Container;
using Osmium.Core.IO;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;

namespace Osmium.Core.Distributed;

/// <summary>A connected remote worker as seen by the coordinator.</summary>
public sealed class RemoteNode : IAsyncDisposable
{
    private readonly SecureChannel _ch;
    private readonly TcpClient _client;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<ulong, Pending> _pending = new();
    private long _nextId;
    private int _busy;
    private DateTime _lastSeen = DateTime.UtcNow;
    private readonly Action<string>? _log;

    public string Endpoint { get; }
    public string Name => _ch.PeerName;
    public int Slots => _ch.PeerSlots;
    public long Memory => _ch.PeerMemory;
    public int Busy => _busy;
    public bool Dead { get; private set; }
    public bool Quarantined { get; set; }
    public bool Usable => !Dead && !Quarantined;
    public long TasksDone;

    private sealed class Pending
    {
        public TaskCompletionSource<(byte Status, string Error, byte[] Header, byte[] Data)> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public byte[] Header = [];
        public MemoryStream Data = new();
        /// <summary>The most result data the call can need; a worker that sends more is dropped.</summary>
        public long MaxData;
    }

    private RemoteNode(string endpoint, TcpClient client, SecureChannel ch, Action<string>? log)
    {
        Endpoint = endpoint; _client = client; _ch = ch; _log = log;
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(HeartbeatAsync);
    }

    public static async Task<RemoteNode> ConnectAsync(string endpoint, ClusterKey key, Action<string>? log, CancellationToken ct)
    {
        var (host, port) = ParseEndpoint(endpoint);
        var client = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await client.ConnectAsync(host, port, timeout.Token);
            var ch = await SecureChannel.ConnectAsync(client.GetStream(), key, Environment.MachineName, timeout.Token);
            return new RemoteNode($"{host}:{port}", client, ch, log);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public static (string Host, int Port) ParseEndpoint(string ep)
    {
        int colon = ep.LastIndexOf(':');
        return colon > 0 && int.TryParse(ep[(colon + 1)..], out int p) ? (ep[..colon].Trim('[', ']'), p) : (ep, Protocol.DefaultPort);
    }

    private async Task HeartbeatAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(2000, _cts.Token);
                await _ch.SendAsync(Protocol.Heartbeat, ReadOnlyMemory<byte>.Empty, _cts.Token);
                if ((DateTime.UtcNow - _lastSeen).TotalSeconds > 10) Fail("no heartbeat for 10 s");
            }
        }
        catch (Exception) when (_cts.IsCancellationRequested || Dead) { }
        catch (Exception e) { Fail(e.Message); }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var (type, body) = await _ch.ReceiveAsync(_cts.Token);
                _lastSeen = DateTime.UtcNow;
                switch (type)
                {
                    case Protocol.Heartbeat: break;
                    case Protocol.ResultBegin:
                    {
                        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(body);
                        if (_pending.TryGetValue(id, out var p)) p.Header = body;
                        break;
                    }
                    case Protocol.ResultData:
                    {
                        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(body);
                        if (_pending.TryGetValue(id, out var p))
                        {
                            if (p.Data.Length + body.Length - 8 > p.MaxData)
                                throw new InvalidDataException("worker sent more result data than the task can need");
                            p.Data.Write(body, 8, body.Length - 8);
                        }
                        break;
                    }
                    case Protocol.ResultEnd:
                    {
                        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(body);
                        if (_pending.TryRemove(id, out var p))
                        {
                            var r = new BlobReader(p.Header);
                            r.U64();
                            byte status = r.B();
                            string err = r.Str(4096);
                            p.Tcs.TrySetResult((status, err, p.Header[r.Position..], p.Data.ToArray()));
                        }
                        break;
                    }
                    default: throw new InvalidDataException($"Unexpected message 0x{type:X2} from worker.");
                }
            }
        }
        catch (Exception e) when (!_cts.IsCancellationRequested) { Fail(e.Message); }
        catch (Exception) { }
    }

    private void Fail(string why)
    {
        if (Dead) return;
        Dead = true;
        _log?.Invoke($"worker {Name} ({Endpoint}) lost: {why}");
        foreach (var p in _pending.Values) p.Tcs.TrySetException(new IOException($"worker {Name} lost: {why}"));
        _pending.Clear();
        _cts.Cancel();
    }

    private async Task<(byte Status, string Error, byte[] Header, byte[] Data)> CallAsync(byte kind, IReadOnlyList<PipelineSpec> specs, byte[] input, long maxData, CancellationToken ct)
    {
        if (Dead) throw new IOException("worker is not connected");
        ulong id = (ulong)Interlocked.Increment(ref _nextId);
        var p = new Pending { MaxData = maxData };
        _pending[id] = p;
        Interlocked.Increment(ref _busy);
        try
        {
            var h = new BlobWriter().U64(id).B(kind).U((ulong)input.Length).U((ulong)specs.Count);
            foreach (var s in specs) h.Str(s.ToString());
            await _ch.SendLargeAsync(Protocol.TaskBegin, h.ToArray(), Protocol.TaskData, Protocol.TaskEnd, id, input, ct);
            using var reg = ct.Register(() =>
            {
                _ = _ch.SendAsync(Protocol.TaskCancel, BitConverter.GetBytes(id), CancellationToken.None);
                p.Tcs.TrySetCanceled();
            });
            var result = await p.Tcs.Task;
            Interlocked.Increment(ref TasksDone);
            return result;
        }
        finally
        {
            _pending.TryRemove(id, out _);
            Interlocked.Decrement(ref _busy);
        }
    }

    public async Task<long[]> TrialsAsync(IReadOnlyList<PipelineSpec> specs, byte[] sample, CancellationToken ct)
    {
        var (status, err, header, _) = await CallAsync(Protocol.KindTrials, specs, sample, 0, ct);
        if (status != 0) throw new IOException($"worker {Name}: {err}");
        var r = new BlobReader(header);
        int n = r.Int(1024);
        if (n != specs.Count) throw new InvalidDataException("worker returned a wrong number of results");
        var sizes = new long[n];
        for (int i = 0; i < n; i++) sizes[i] = r.I();
        if (!r.End) throw new InvalidDataException("trailing bytes after the trial results");
        return sizes;
    }

    /// <summary>
    /// Compresses one block on the worker. The result is checked against the request before it is returned (same
    /// pipeline, stage sizes and payload within what this block can need: <see cref="WorkerResult"/>); a result that
    /// fails the check throws <see cref="WorkerResultException"/>. The caller still has to decode it and compare.
    /// </summary>
    public async Task<CompressedBlock> CompressAsync(PipelineSpec spec, byte[] raw, CancellationToken ct)
    {
        var (status, err, header, data) = await CallAsync(Protocol.KindCompress, [spec], raw, WorkerResult.MaxPayload(spec, raw.Length), ct);
        if (status != 0) throw new IOException($"worker {Name}: {err}");
        BlockDescriptor desc;
        long len;
        try
        {
            var r = new BlobReader(header);
            desc = BlockDescriptor.Deserialize(r.Bytes(1 << 16), MethodRegistry.Default);
            len = r.Long(BlockLimits.MaxRawSize * 4);
            if (!r.End) throw new InvalidDataException("trailing bytes after the result header");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or FormatException or OverflowException)
        {
            throw new WorkerResultException($"unreadable result ({e.Message})");
        }
        if (len != data.Length) throw new WorkerResultException("result length mismatch");
        WorkerResult.Check(desc, spec, raw.Length, data.Length);
        return new CompressedBlock(desc, data, Name);
    }

    public async ValueTask DisposeAsync()
    {
        try { if (!Dead) await _ch.SendAsync(Protocol.Bye, ReadOnlyMemory<byte>.Empty, CancellationToken.None); } catch (Exception) { }
        Dead = true;
        _cts.Cancel();
        await _ch.DisposeAsync();
        _client.Dispose();
    }
}

/// <summary>A set of connected workers plus the local machine.</summary>
public sealed class Cluster : IAsyncDisposable
{
    public List<RemoteNode> Nodes { get; } = [];
    public int LocalSlots { get; init; } = Environment.ProcessorCount;
    public Action<string>? Log { get; init; }
    public int RemoteSlots => Nodes.Where(n => n.Usable).Sum(n => n.Slots);

    public static async Task<Cluster> ConnectAsync(IEnumerable<string> endpoints, ClusterKey key, int localSlots, Action<string>? log, CancellationToken ct)
    {
        var c = new Cluster { LocalSlots = localSlots, Log = log };
        foreach (var ep in endpoints.Distinct())
        {
            try
            {
                var n = await RemoteNode.ConnectAsync(ep, key, log, ct);
                c.Nodes.Add(n);
                log?.Invoke($"connected to worker {n.Name} ({n.Endpoint}): {n.Slots} slot(s), {n.Memory >> 20} MiB");
            }
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException or OperationCanceledException)
            {
                log?.Invoke($"cannot use worker {ep}: {e.Message}");
            }
        }
        return c;
    }

    public ITrialRunner TrialRunner(MemoryGate gate, double spotCheckRate = 0.05) => new DistributedTrialRunner(this, new LocalTrialRunner(LocalSlots, gate), spotCheckRate);
    /// <param name="shipSymmetric">Experimental: also ship CM/PPMd blocks (their local verification costs as much as compressing).</param>
    public IBlockCompressor BlockCompressor(bool shipSymmetric = false) => new DistributedBlockCompressor(this, shipSymmetric);

    public async ValueTask DisposeAsync()
    {
        foreach (var n in Nodes) await n.DisposeAsync();
    }
}

/// <summary>Splits trial batches across the local machine and remote workers in proportion to free slots.
/// About 5 % of the successful remote results of deterministic pipelines, drawn at random for every batch so that a
/// worker cannot tell which, are recomputed locally; a mismatch, or a size no sample can have, quarantines the worker.
/// A trial the worker reports as failed runs locally instead and is not held against it.</summary>
public sealed class DistributedTrialRunner(Cluster cluster, LocalTrialRunner local, double spotCheckRate) : ITrialRunner
{
    public async Task<long[]> RunAsync(IReadOnlyList<PipelineSpec> specs, byte[] sample, CancellationToken ct)
    {
        var nodes = cluster.Nodes.Where(n => n.Usable && specs.All(s => s.EncodeMemory(sample.Length) <= n.Memory)).ToList();
        if (nodes.Count == 0 || specs.Count < 2) return await local.RunAsync(specs, sample, ct);
        var result = new long[specs.Count];
        var assignment = new List<int>[nodes.Count + 1];
        for (int i = 0; i < assignment.Length; i++) assignment[i] = [];
        // weighted round-robin: slot 0 is local
        var weights = new[] { cluster.LocalSlots }.Concat(nodes.Select(n => Math.Max(1, n.Slots - n.Busy))).ToArray();
        var credit = new double[weights.Length];
        for (int i = 0; i < specs.Count; i++)
        {
            int best = 0;
            for (int k = 0; k < weights.Length; k++)
            {
                credit[k] += weights[k];
                if (credit[k] > credit[best]) best = k;
            }
            credit[best] -= weights.Sum();
            assignment[best].Add(i);
        }

        async Task RunLocal(List<int> idx)
        {
            if (idx.Count == 0) return;
            var sizes = await local.RunAsync(idx.Select(i => specs[i]).ToList(), sample, ct);
            for (int j = 0; j < idx.Count; j++) result[idx[j]] = sizes[j];
        }

        async Task RunRemote(RemoteNode node, List<int> idx)
        {
            if (idx.Count == 0) return;
            var sub = idx.Select(i => specs[i]).ToList();
            long[] sizes;
            try { sizes = await node.TrialsAsync(sub, sample, ct); }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                cluster.Log?.Invoke($"trials on {node.Name} failed ({e.Message}); running locally");
                await RunLocal(idx);
                return;
            }
            async Task Quarantine(string why)
            {
                node.Quarantined = true;
                cluster.Log?.Invoke($"worker {node.Name} {why}; quarantined");
                await RunLocal(idx);
            }
            for (int j = 0; j < idx.Count; j++)
                if (sizes[j] < -1 || sizes[j] > WorkerResult.MaxPayload(sub[j], sample.Length))
                {
                    await Quarantine($"returned an impossible trial size {sizes[j]} for {sub[j]}");
                    return;
                }
            // Failed trials (-1) run here; successful deterministic ones are spot-checked at random.
            var failed = Enumerable.Range(0, idx.Count).Where(j => sizes[j] < 0).ToList();
            var check = Enumerable.Range(0, idx.Count)
                .Where(j => sizes[j] >= 0 && sub[j].Deterministic && RandomNumberGenerator.GetInt32(1_000_000) < spotCheckRate * 1_000_000).ToList();
            var rerun = failed.Concat(check).ToList();
            if (rerun.Count > 0)
            {
                var here = await local.RunAsync(rerun.Select(j => sub[j]).ToList(), sample, ct);
                for (int k = 0; k < rerun.Count; k++)
                {
                    int j = rerun[k];
                    // A size that only one side could compute (the other ran out of memory, say) is no proof of a lie.
                    if (sizes[j] >= 0 && here[k] >= 0 && here[k] != sizes[j])
                    {
                        await Quarantine($"returned a wrong trial result for {sub[j]}");
                        return;
                    }
                    sizes[j] = here[k];
                }
            }
            for (int j = 0; j < idx.Count; j++) result[idx[j]] = sizes[j];
        }

        var tasks = new List<Task> { RunLocal(assignment[0]) };
        for (int k = 0; k < nodes.Count; k++) tasks.Add(RunRemote(nodes[k], assignment[k + 1]));
        await Task.WhenAll(tasks);
        return result;
    }
}

/// <summary>Ships asymmetric-codec blocks (cheap to verify) to idle workers; verifies every result locally.</summary>
public sealed class DistributedBlockCompressor(Cluster cluster, bool shipSymmetric = false) : IBlockCompressor
{
    private int _localBusy;

    public static bool WorthShipping(PipelineSpec s) =>
        s.EncodeSpeed() > 0 && s.Codec.Method.DecodeSpeed(s.Codec.Params) / s.Codec.Method.EncodeSpeed(s.Codec.Params) >= 4;

    public async Task<CompressedBlock> CompressAsync(PipelineSpec spec, byte[] raw, CodecContext ctx)
    {
        if ((shipSymmetric || WorthShipping(spec)) && Volatile.Read(ref _localBusy) >= cluster.LocalSlots)
        {
            var node = cluster.Nodes.Where(n => n.Usable && n.Busy < n.Slots && spec.EncodeMemory(raw.Length) <= n.Memory)
                .OrderBy(n => (double)n.Busy / n.Slots).FirstOrDefault();
            if (node is not null)
            {
                CompressedBlock? c = null;
                try { c = await node.CompressAsync(spec, raw, ctx.Token); }
                catch (WorkerResultException e)
                {
                    node.Quarantined = true;
                    cluster.Log?.Invoke($"worker {node.Name} returned a block that does not match the request ({e.Message}); quarantined");
                }
                catch (Exception e) when (e is not OperationCanceledException || !ctx.Token.IsCancellationRequested)
                {
                    cluster.Log?.Invoke($"block on {node.Name} failed ({e.Message}); compressing locally");
                }
                if (c is not null)
                {
                    if (DecodesTo(c, raw, ctx.Token)) return c;
                    node.Quarantined = true;
                    cluster.Log?.Invoke($"worker {node.Name} returned a block that does not decode correctly; quarantined");
                }
            }
        }
        Interlocked.Increment(ref _localBusy);
        try { return await LocalBlockCompressor.Instance.CompressAsync(spec, raw, ctx); }
        finally { Interlocked.Decrement(ref _localBusy); }
    }

    /// <summary>
    /// Decodes a checked worker block and compares it with the raw bytes. The block has the requested pipeline and stage
    /// sizes within <see cref="WorkerResult"/>'s bounds, so decoding needs no more memory than the builder reserved for
    /// this block (the spec's decode memory); any failure but the job's own cancellation, out of memory included, is the
    /// worker's fault, never the job's.
    /// </summary>
    private static bool DecodesTo(CompressedBlock c, byte[] raw, CancellationToken ct)
    {
        try
        {
            var back = PipelineExecutor.Decode(c.Descriptor, c.Payload, new CodecContext { Token = ct });
            return back.AsSpan().SequenceEqual(raw);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}

/// <summary>A worker's block does not match the request: the worker is quarantined.</summary>
public sealed class WorkerResultException(string message) : IOException(message);

/// <summary>
/// The bounds a worker's compressed block must keep before the coordinator decodes it: the requested pipeline, the
/// block's exact length as the first stage size, filters that keep the length keeping it, other filters and the payload
/// within a small overhead of the block. A hostile worker can therefore never make the coordinator allocate more than an
/// honest block of this size needs.
/// </summary>
public static class WorkerResult
{
    /// <summary>The largest output a filter that may change the length (the text filter) can give for <paramref name="raw"/> bytes.</summary>
    public static long MaxFilterOutput(long raw) => raw * 2 + (256 << 10);

    /// <summary>The largest payload a block of <paramref name="raw"/> bytes under <paramref name="spec"/> can have.</summary>
    public static long MaxPayload(PipelineSpec spec, long raw)
    {
        long codecInput = spec.Filters.All(f => f.Method is Filters.SameLengthFilter) ? raw : MaxFilterOutput(raw);
        return codecInput + codecInput / 4 + (64 << 10);
    }

    public static void Check(BlockDescriptor d, PipelineSpec spec, long raw, long payload)
    {
        if (!d.Spec.Equals(spec)) throw new WorkerResultException($"pipeline {d.Spec} instead of {spec}");
        if (d.InputSizes.Length != spec.Stages.Count) throw new WorkerResultException("wrong number of stage sizes");
        if (d.InputSizes[0] != raw) throw new WorkerResultException($"block size {d.InputSizes[0]} instead of {raw}");
        for (int i = 1; i < d.InputSizes.Length; i++)
        {
            bool sameLength = spec.Stages[i - 1].Method is Filters.SameLengthFilter;
            if (sameLength ? d.InputSizes[i] != d.InputSizes[i - 1] : d.InputSizes[i] > MaxFilterOutput(raw))
                throw new WorkerResultException($"stage {i + 1} size {d.InputSizes[i]} is impossible for a {raw}-byte block");
        }
        if (payload > MaxPayload(spec, raw)) throw new WorkerResultException($"payload of {payload} bytes for a {raw}-byte block");
    }
}

internal static class SpecSpeed
{
    public static double EncodeSpeed(this PipelineSpec s) => s.Codec.Method.EncodeSpeed(s.Codec.Params);
}
