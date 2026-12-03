using System.Net;
using System.Net.Sockets;
using Osmium.Core.Distributed;
using Osmium.Core.IO;

namespace Osmium.Core.Tests;

/// <summary>A worker checks every size and count a coordinator sends before it allocates anything.</summary>
public class ClusterWorkerLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Running : IAsyncDisposable
    {
        public required WorkerServer Server { get; init; }
        public required int Port { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required Task Run { get; init; }

        public async ValueTask DisposeAsync()
        {
            Cts.Cancel();
            await Run;
            Cts.Dispose();
        }
    }

    private static Running Start(ClusterKey key, long memory = 64L << 20)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var server = new WorkerServer(new WorkerOptions { Key = key, Port = port, Bind = IPAddress.Loopback, Slots = 1, Memory = memory, Discovery = false });
        return new Running { Server = server, Port = port, Cts = cts, Run = server.RunAsync(cts.Token) };
    }

    private static async Task<(TcpClient Client, SecureChannel Channel)> CoordinatorAsync(ClusterKey key, int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, Ct);
        return (client, await SecureChannel.ConnectAsync(client.GetStream(), key, "test", Ct));
    }

    private static Task BeginAsync(SecureChannel ch, ulong id, ulong length) =>
        ch.SendAsync(Protocol.TaskBegin, new BlobWriter().U64(id).B(Protocol.KindCompress).U(length).U(1).Str("zstd(level=1)").ToArray(), Ct);

    /// <summary>The next result header (heartbeats skipped): task id and status.</summary>
    private static async Task<(ulong Id, byte Status, string Error)> NextResultAsync(SecureChannel ch)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var (type, body) = await ch.ReceiveAsync(timeout.Token);
            if (type != Protocol.ResultBegin) continue;
            var r = new BlobReader(body);
            return (r.U64(), r.B(), r.Str());
        }
    }

    [Theory]
    [InlineData(ulong.MaxValue)]        // negative as a signed size
    [InlineData((1UL << 30) + 1)]       // above the block limit
    public async Task AnImpossibleInputSizeIsRefusedAndTheConnectionStays(ulong length)
    {
        var key = ClusterKey.Generate();
        await using var w = Start(key);
        var (client, ch) = await CoordinatorAsync(key, w.Port);
        using var ownedClient = client;
        await using var ownedChannel = ch;
        await BeginAsync(ch, 7, length);
        var (id, status, _) = await NextResultAsync(ch);
        Assert.Equal(7UL, id);
        Assert.Equal(1, status);
        // Still connected: a normal task gets its answer.
        await BeginAsync(ch, 8, 16);
        await ch.SendAsync(Protocol.TaskData, (byte[])[.. BitConverter.GetBytes(8UL), .. new byte[16]], Ct);
        await ch.SendAsync(Protocol.TaskEnd, BitConverter.GetBytes(8UL), Ct);
        var next = await NextResultAsync(ch);
        Assert.Equal((8UL, (byte)0), (next.Id, next.Status));
    }

    [Fact]
    public async Task UploadBuffersCountAgainstTheWorkersMemory()
    {
        var key = ClusterKey.Generate();
        await using var w = Start(key, memory: 64L << 20);
        var (client, ch) = await CoordinatorAsync(key, w.Port);
        using var ownedClient = client;
        await using var ownedChannel = ch;
        // The first 40 MiB upload fits the 64 MiB budget; a second one while it is open does not.
        await BeginAsync(ch, 1, 40 << 20);
        await BeginAsync(ch, 2, 40 << 20);
        var (id, status, error) = await NextResultAsync(ch);
        Assert.Equal(2UL, id);
        Assert.Equal(1, status);
        Assert.Contains("memory", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenTasksPerConnectionAreCapped()
    {
        var key = ClusterKey.Generate();
        await using var w = Start(key);
        var (client, ch) = await CoordinatorAsync(key, w.Port);
        using var ownedClient = client;
        await using var ownedChannel = ch;
        for (ulong i = 1; i <= WorkerServer.MaxTasksPerConnection + 1; i++) await BeginAsync(ch, i, 0);
        var (id, status, _) = await NextResultAsync(ch);
        Assert.Equal((ulong)WorkerServer.MaxTasksPerConnection + 1, id);
        Assert.Equal(1, status);
    }

    [Fact]
    public async Task ConnectionsFromOneAddressAreCapped()
    {
        var key = ClusterKey.Generate();
        await using var w = Start(key);
        var open = new List<RemoteNode>();
        try
        {
            for (int i = 0; i < WorkerServer.MaxConnectionsPerAddress; i++)
                open.Add(await RemoteNode.ConnectAsync($"127.0.0.1:{w.Port}", key, null, Ct));
            var e = await Assert.ThrowsAsync<InvalidDataException>(() => RemoteNode.ConnectAsync($"127.0.0.1:{w.Port}", key, null, Ct));
            Assert.Contains("too many", e.Message, StringComparison.OrdinalIgnoreCase);
            // Once one closes, another can connect (the worker notices the close within moments).
            await open[0].DisposeAsync();
            open.RemoveAt(0);
            for (int attempt = 0; ; attempt++)
            {
                try { open.Add(await RemoteNode.ConnectAsync($"127.0.0.1:{w.Port}", key, null, Ct)); break; }
                catch (InvalidDataException) when (attempt < 20) { await Task.Delay(250, Ct); }
            }
        }
        finally
        {
            foreach (var n in open) await n.DisposeAsync();
        }
    }
}
