using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Osmium.Core.Container;
using Osmium.Core.IO;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Distributed;

public sealed record WorkerOptions
{
    public required ClusterKey Key { get; init; }
    public int Port { get; init; } = Protocol.DefaultPort;
    /// <summary>The address the worker listens on, for TCP and for discovery; Any for all.</summary>
    public IPAddress Bind { get; init; } = IPAddress.Any;
    public int DiscoveryPort { get; init; } = Protocol.DiscoveryPort;
    public int Slots { get; init; } = Environment.ProcessorCount;
    public long Memory { get; init; } = MemoryBudgets.Default();
    public string Name { get; init; } = Environment.MachineName;
    public bool Discovery { get; init; } = true;
    public Action<string>? Log { get; init; }
    /// <summary>A coordinator that sends nothing for this long (it sends a heartbeat every 2 s) is disconnected.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

public sealed record WorkerStats(int Connections, int Running, long TasksDone, long BytesIn, long BytesOut);

/// <summary>
/// A worker node: executes trial batches and block compressions for authenticated coordinators.
/// Workers only ever receive anonymous byte blobs and pipeline specs — never file names, never keys.
/// (They DO see file contents in plaintext; do not lend work to machines you do not trust.)
/// </summary>
public sealed class WorkerServer(WorkerOptions o)
{
    /// <summary>Tasks one coordinator connection may have open at a time.</summary>
    public const int MaxTasksPerConnection = 64;
    /// <summary>Authenticated connections from one address, and in total.</summary>
    public const int MaxConnectionsPerAddress = 4, MaxConnections = 16;

    private readonly SemaphoreSlim _slots = new(Math.Max(1, o.Slots));
    private readonly SemaphoreSlim _handshakes = new(8);
    private readonly MemoryGate _mem = new(o.Memory);
    private int _connections, _running;
    private long _done, _in, _out;

    public WorkerStats Stats => new(_connections, _running, Interlocked.Read(ref _done), Interlocked.Read(ref _in), Interlocked.Read(ref _out));

    private void Log(string s) => o.Log?.Invoke(s);

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(o.Bind, o.Port);
        listener.Start();
        Log($"worker '{o.Name}' listening on {o.Bind}:{o.Port} with {o.Slots} slot(s), {o.Memory >> 20} MiB budget");
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task? disc = o.Discovery ? Discovery.RespondAsync(o.Key, port, o.Name, o.Slots, Log, ct, o.Bind, o.DiscoveryPort) : null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = HandleAsync(client, ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            listener.Stop();
            if (disc is not null) try { await disc; } catch (OperationCanceledException) { }
        }
    }

    private sealed class Incoming(ulong id, byte kind, string[] specs, byte[] buffer, MemoryGate.Lease upload)
    {
        public ulong Id = id;
        public byte Kind = kind;
        public string[] Specs = specs;
        public byte[] Buffer = buffer;
        public int Filled;
        public CancellationTokenSource Cts = new();
        private int _released;

        /// <summary>Gives the input buffer's memory back to the budget (once, whoever calls first).</summary>
        public void ReleaseUpload()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) upload.Dispose();
        }
    }

    private readonly Dictionary<IPAddress, int> _byAddress = [];
    private int _total;

    /// <summary>Counts a connection from <paramref name="address"/>; null when it is one too many.</summary>
    private string? Admit(IPAddress address)
    {
        lock (_byAddress)
        {
            int n = _byAddress.GetValueOrDefault(address);
            if (n >= MaxConnectionsPerAddress) return "too many connections from this PC";
            if (_total >= MaxConnections) return "too many connections";
            _byAddress[address] = n + 1;
            _total++;
            return null;
        }
    }

    private void Leave(IPAddress address)
    {
        lock (_byAddress)
        {
            if (--_byAddress[address] == 0) _byAddress.Remove(address);
            _total--;
        }
    }

    /// <summary>Serves one accepted connection and owns it for its whole life: whatever happens, it is closed here.</summary>
    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try { await ServeAsync(client, ct); }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidDataException)
            {
                Log($"connection ended: {e.Message}");
            }
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        var endpoint = client.Client.RemoteEndPoint as IPEndPoint;
        var address = endpoint?.Address is { IsIPv4MappedToIPv6: true } a ? a.MapToIPv4() : endpoint?.Address ?? IPAddress.None;
        string remote = endpoint?.ToString() ?? "?";
        string? refuse = Admit(address);
        try { await ServeAdmittedAsync(client, remote, refuse, ct); }
        finally { if (refuse is null) Leave(address); }
    }

    private async Task ServeAdmittedAsync(TcpClient client, string remote, string? refuse, CancellationToken ct)
    {
        client.NoDelay = true;
        SecureChannel ch;
        if (!await _handshakes.WaitAsync(0, ct)) return;
        try
        {
            using var hsTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hsTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            ch = await SecureChannel.AcceptAsync(client.GetStream(), o.Key, o.Name, o.Slots, o.Memory, hsTimeout.Token, refuse);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or SocketException
                                       or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            Log($"rejected {remote}: {e.Message}");
            client.Dispose();
            await Task.Delay(1000, CancellationToken.None); // slow down guessing
            return;
        }
        finally { _handshakes.Release(); }
        ch.IdleTimeout = o.IdleTimeout;

        Interlocked.Increment(ref _connections);
        Log($"coordinator '{ch.PeerName}' connected from {remote}");
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = new ConcurrentDictionary<ulong, Incoming>();
        var heartbeat = Task.Run(async () =>
        {
            try
            {
                while (!connCts.IsCancellationRequested)
                {
                    await Task.Delay(2000, connCts.Token);
                    await ch.SendAsync(Protocol.Heartbeat, BitConverter.GetBytes(_running), connCts.Token);
                }
            }
            catch (Exception) { connCts.Cancel(); }
        });
        try
        {
            while (!connCts.IsCancellationRequested)
            {
                var (type, body) = await ch.ReceiveAsync(connCts.Token);
                switch (type)
                {
                    case Protocol.Heartbeat: break;
                    case Protocol.Bye: return;
                    case Protocol.TaskBegin:
                    {
                        var r = new BlobReader(body);
                        ulong id = r.U64();
                        byte kind = r.B();
                        ulong len = r.U();
                        int n = r.Int(1024);
                        var specs = new string[n];
                        for (int i = 0; i < n; i++) specs[i] = r.Str(8192);
                        // Every size and count is checked, and the input charged to the memory budget, before allocating.
                        string? refused =
                            len > (ulong)Math.Min(BlockLimits.MaxRawSize, o.Memory) ? "input too large" :
                            tasks.ContainsKey(id) ? "duplicate task id" :
                            tasks.Count >= MaxTasksPerConnection ? "too many open tasks" : null;
                        MemoryGate.Lease upload = default;
                        if (refused is null && !_mem.TryAcquire((long)len, out upload))
                            refused = $"not enough memory free for a {len >> 20} MiB input; try again later";
                        if (refused is not null) { await SendFailure(ch, id, refused, connCts.Token); break; }
                        tasks[id] = new Incoming(id, kind, specs, new byte[len], upload);
                        break;
                    }
                    case Protocol.TaskData:
                    {
                        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(body);
                        if (!tasks.TryGetValue(id, out var t)) break;
                        int n = body.Length - 8;
                        if (t.Filled + n > t.Buffer.Length) throw new InvalidDataException("Task data overflow.");
                        body.AsSpan(8).CopyTo(t.Buffer.AsSpan(t.Filled));
                        t.Filled += n;
                        break;
                    }
                    case Protocol.TaskEnd:
                    {
                        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(body);
                        if (tasks.TryGetValue(id, out var t)) _ = ExecuteAsync(ch, t, tasks, connCts.Token);
                        break;
                    }
                    case Protocol.TaskCancel:
                    {
                        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(body);
                        if (tasks.TryRemove(id, out var t)) { t.Cts.Cancel(); t.ReleaseUpload(); }
                        break;
                    }
                    default: throw new InvalidDataException($"Unknown message 0x{type:X2}.");
                }
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or SocketException or EndOfStreamException)
        {
            Log($"coordinator '{ch.PeerName}' disconnected: {e.Message}");
        }
        finally
        {
            connCts.Cancel();
            foreach (var t in tasks.Values) { t.Cts.Cancel(); t.ReleaseUpload(); }
            Interlocked.Decrement(ref _connections);
            client.Dispose(); // also ends a send stuck in the socket
            try { await heartbeat; } catch (Exception) { }
            await ch.DisposeAsync();
        }
    }

    private static async Task SendFailure(SecureChannel ch, ulong id, string error, CancellationToken ct)
    {
        var w = new BlobWriter().U64(id).B(1).Str(error).ToArray();
        await ch.SendAsync(Protocol.ResultBegin, w, ct);
        await ch.SendAsync(Protocol.ResultEnd, BitConverter.GetBytes(id), ct);
    }

    private async Task ExecuteAsync(SecureChannel ch, Incoming t, ConcurrentDictionary<ulong, Incoming> tasks, CancellationToken connCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(connCt, t.Cts.Token);
        var ct = linked.Token;
        try
        {
            // The input's memory is counted again inside the encode estimates below.
            t.ReleaseUpload();
            if (t.Filled != t.Buffer.Length) { await SendFailure(ch, t.Id, "incomplete input", connCt); return; }
            var reg = MethodRegistry.Default;
            var specs = t.Specs.Select(s => PipelineSpec.Parse(s, reg)).ToList();
            long mem = specs.Max(s => s.EncodeMemory(t.Buffer.Length));
            if (mem > o.Memory) { await SendFailure(ch, t.Id, $"needs {mem >> 20} MiB, worker allows {o.Memory >> 20} MiB", connCt); return; }
            Interlocked.Add(ref _in, t.Buffer.Length);
            if (t.Kind == Protocol.KindTrials)
            {
                var sizes = new long[specs.Count];
                await Parallel.ForEachAsync(Enumerable.Range(0, specs.Count), new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = o.Slots }, async (i, token) =>
                {
                    await _slots.WaitAsync(token);
                    Interlocked.Increment(ref _running);
                    try
                    {
                        using var lease = _mem.Acquire(specs[i].EncodeMemory(t.Buffer.Length), token);
                        try { sizes[i] = PipelineExecutor.TrialSize(specs[i], t.Buffer, new CodecContext { Token = token }); }
                        catch (Exception e) when (e is not OperationCanceledException) { sizes[i] = -1; }
                    }
                    finally { Interlocked.Decrement(ref _running); _slots.Release(); }
                });
                var w = new BlobWriter().U64(t.Id).B(0).Str("").U((ulong)sizes.Length);
                foreach (var s in sizes) w.I(s);
                await ch.SendAsync(Protocol.ResultBegin, w.ToArray(), connCt);
                await ch.SendAsync(Protocol.ResultEnd, BitConverter.GetBytes(t.Id), connCt);
            }
            else
            {
                BlockDescriptor desc;
                byte[] payload;
                bool verified;
                await _slots.WaitAsync(ct);
                Interlocked.Increment(ref _running);
                try
                {
                    using var lease = _mem.Acquire(mem, ct);
                    (desc, payload) = PipelineExecutor.Encode(specs[0], t.Buffer, new CodecContext { Token = ct });
                    // Workers verify their own output before returning it; the coordinator verifies again.
                    var back = PipelineExecutor.Decode(desc, payload, new CodecContext { Token = ct });
                    verified = back.AsSpan().SequenceEqual(t.Buffer);
                }
                finally { Interlocked.Decrement(ref _running); _slots.Release(); }
                // The slot is free while the result travels: a slow link does not hold back other tasks.
                if (!verified) { await SendFailure(ch, t.Id, "self-verification failed", connCt); return; }
                var header = new BlobWriter().U64(t.Id).B(0).Str("").Bytes(desc.Serialize()).U((ulong)payload.Length).ToArray();
                await ch.SendLargeAsync(Protocol.ResultBegin, header, Protocol.ResultData, Protocol.ResultEnd, t.Id, payload, connCt);
                Interlocked.Add(ref _out, payload.Length);
            }
            Interlocked.Increment(ref _done);
        }
        catch (OperationCanceledException) { }
        catch (Exception) when (connCt.IsCancellationRequested) { } // the connection is gone
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException or ArgumentException)
        {
            try { await SendFailure(ch, t.Id, e.Message, connCt); } catch (Exception) { }
        }
        finally
        {
            t.ReleaseUpload();
            tasks.TryRemove(t.Id, out _);
            t.Buffer = [];
        }
    }
}
