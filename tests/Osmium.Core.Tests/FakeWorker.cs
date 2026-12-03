using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Osmium.Core.Distributed;
using Osmium.Core.IO;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests;

/// <summary>A task as a coordinator sent it.</summary>
public sealed record FakeTask(ulong Id, byte Kind, IReadOnlyList<PipelineSpec> Specs, byte[] Input);

/// <summary>
/// A worker that speaks the cluster protocol but answers tasks the way a test tells it to: honestly, with wrong data,
/// slowly or never. It counts its open connections so tests can check that nothing stays open.
/// </summary>
public sealed class FakeWorker : IAsyncDisposable
{
    public delegate Task Answer(SecureChannel ch, FakeTask task, CancellationToken ct);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly ClusterKey _key;
    private readonly Answer _answer;
    private readonly int _slots;
    private readonly bool _heartbeat;
    private readonly TimeSpan _stallUploads;
    private readonly Task _run;
    private int _open;

    public int Port { get; }
    public string Endpoint => $"127.0.0.1:{Port}";
    public int OpenConnections => Volatile.Read(ref _open);
    public ConcurrentQueue<FakeTask> Received { get; } = new();

    /// <param name="stallUploads">Stop reading for this long once a task begins (heartbeats go on), so the
    /// coordinator's upload blocks; then read on (and notice a closed connection).</param>
    public FakeWorker(ClusterKey key, Answer answer, int slots = 2, bool heartbeat = true, TimeSpan stallUploads = default)
    {
        _key = key; _answer = answer; _slots = slots; _heartbeat = heartbeat; _stallUploads = stallUploads;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _run = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception) when (_cts.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var owned = client;
        SecureChannel ch;
        try { ch = await SecureChannel.AcceptAsync(client.GetStream(), _key, "fake", _slots, 1L << 30, _cts.Token); }
        catch (Exception) { return; }
        Interlocked.Increment(ref _open);
        using var conn = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        try
        {
            if (_heartbeat)
                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (true)
                        {
                            await Task.Delay(300, conn.Token);
                            await ch.SendAsync(Protocol.Heartbeat, ReadOnlyMemory<byte>.Empty, conn.Token);
                        }
                    }
                    catch (Exception) { }
                });
            var open = new Dictionary<ulong, (byte Kind, string[] Specs, MemoryStream Data)>();
            while (true)
            {
                var (type, body) = await ch.ReceiveAsync(conn.Token);
                switch (type)
                {
                    case Protocol.TaskBegin:
                    {
                        var r = new BlobReader(body);
                        ulong id = r.U64();
                        byte kind = r.B();
                        r.U();
                        int n = r.Int(1024);
                        var specs = new string[n];
                        for (int i = 0; i < n; i++) specs[i] = r.Str(8192);
                        open[id] = (kind, specs, new MemoryStream());
                        if (_stallUploads > TimeSpan.Zero) await Task.Delay(_stallUploads, conn.Token);
                        break;
                    }
                    case Protocol.TaskData:
                    {
                        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(body);
                        if (open.TryGetValue(id, out var t)) t.Data.Write(body, 8, body.Length - 8);
                        break;
                    }
                    case Protocol.TaskEnd:
                    {
                        ulong id = BinaryPrimitives.ReadUInt64LittleEndian(body);
                        if (!open.Remove(id, out var t)) break;
                        var task = new FakeTask(id, t.Kind, t.Specs.Select(s => PipelineSpec.Parse(s, MethodRegistry.Default)).ToList(), t.Data.ToArray());
                        Received.Enqueue(task);
                        _ = Task.Run(async () => { try { await _answer(ch, task, conn.Token); } catch (Exception) { } });
                        break;
                    }
                    case Protocol.Bye: return;
                }
            }
        }
        catch (Exception) { }
        finally
        {
            conn.Cancel();
            Interlocked.Decrement(ref _open);
            await ch.DisposeAsync();
        }
    }

    /// <summary>Waits until no coordinator connection is open, or fails the test after <paramref name="seconds"/>.</summary>
    public async Task AssertNoConnectionAsync(int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (OpenConnections > 0 && DateTime.UtcNow < until) await Task.Delay(50);
        Assert.Equal(0, OpenConnections);
    }

    // ------------------------------------------------------------------ answers

    /// <summary>Never answers (the worker keeps sending heartbeats).</summary>
    public static Task Never(SecureChannel ch, FakeTask t, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);

    public static Task SendBlockAsync(SecureChannel ch, ulong id, BlockDescriptor desc, byte[] payload, CancellationToken ct) =>
        SendBlockAsync(ch, id, desc.Serialize(), payload, ct);

    public static Task SendBlockAsync(SecureChannel ch, ulong id, byte[] descriptor, byte[] payload, CancellationToken ct)
    {
        var header = new BlobWriter().U64(id).B(0).Str("").Bytes(descriptor).U((ulong)payload.Length).ToArray();
        return ch.SendLargeAsync(Protocol.ResultBegin, header, Protocol.ResultData, Protocol.ResultEnd, id, payload, ct);
    }

    public static async Task SendTrialsAsync(SecureChannel ch, ulong id, IReadOnlyList<long> sizes, CancellationToken ct)
    {
        var w = new BlobWriter().U64(id).B(0).Str("").U((ulong)sizes.Count);
        foreach (var s in sizes) w.I(s);
        await ch.SendAsync(Protocol.ResultBegin, w.ToArray(), ct);
        await ch.SendAsync(Protocol.ResultEnd, BitConverter.GetBytes(id), ct);
    }

    /// <summary>Answers every task as an honest worker would.</summary>
    public static async Task Honest(SecureChannel ch, FakeTask t, CancellationToken ct)
    {
        if (t.Kind == Protocol.KindTrials)
        {
            await SendTrialsAsync(ch, t.Id, t.Specs.Select(s => PipelineExecutor.TrialSize(s, t.Input, CodecContext.None)).ToList(), ct);
            return;
        }
        var (d, p) = PipelineExecutor.Encode(t.Specs[0], t.Input, CodecContext.None);
        await SendBlockAsync(ch, t.Id, d, p, ct);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        await _run;
        _cts.Dispose();
    }
}
