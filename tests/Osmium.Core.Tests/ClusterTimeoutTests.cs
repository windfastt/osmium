using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Osmium.Core.Container;
using Osmium.Core.Distributed;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;

namespace Osmium.Core.Tests;

/// <summary>A slow, stuck or unreachable worker never hangs a job, and no connection stays open.</summary>
public class ClusterTimeoutTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly MethodRegistry Reg = MethodRegistry.Default;

    private static byte[] Block(int n) =>
        Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, n / 24 + 1).Select(i => $"cluster block line {i % 97,5}\n")))[..n];

    /// <summary>Fails the test instead of hanging it.</summary>
    private static async Task<T> Within<T>(Task<T> task, int seconds = 30)
    {
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds), Ct));
        Assert.True(done == task, $"still waiting after {seconds} s");
        return await task;
    }

    private static async Task<Cluster> ConnectAsync(FakeWorker w, ClusterKey key)
    {
        var cluster = await Cluster.ConnectAsync([w.Endpoint], key, 0, null, Ct);
        Assert.Single(cluster.Nodes).MinCallTime = TimeSpan.FromSeconds(1);
        return cluster;
    }

    [Fact]
    public async Task AWorkerThatHeartbeatsButNeverAnswersABlockIsGivenUp()
    {
        var key = ClusterKey.Generate();
        await using var w = new FakeWorker(key, FakeWorker.Never);
        await using var cluster = await ConnectAsync(w, key);
        var raw = Block(64 << 10);
        var c = await Within(cluster.BlockCompressor(shipSymmetric: true).CompressAsync(PipelineSpec.Parse("lzma(dict=1M)", Reg), raw, new CodecContext { Token = Ct }));
        Assert.Equal("local", c.Node);
        Assert.False(cluster.Nodes[0].Usable);
        await w.AssertNoConnectionAsync();
    }

    [Fact]
    public async Task AWorkerThatHeartbeatsButNeverAnswersTrialsIsGivenUp()
    {
        var key = ClusterKey.Generate();
        await using var w = new FakeWorker(key, FakeWorker.Never);
        await using var cluster = await ConnectAsync(w, key);
        var specs = new[] { "zstd(level=3)", "zstd(level=9)", "lzma(dict=64K)" }.Select(s => PipelineSpec.Parse(s, Reg)).ToList();
        var sample = Block(16 << 10);
        var sizes = await Within(cluster.TrialRunner(new MemoryGate(1L << 30)).RunAsync(specs, sample, Ct));
        Assert.Equal(await new LocalTrialRunner(1, new MemoryGate(1L << 30)).RunAsync(specs, sample, Ct), sizes);
        Assert.False(cluster.Nodes[0].Usable);
        await w.AssertNoConnectionAsync();
    }

    [Fact]
    public async Task AWorkerThatStopsReadingAnUploadIsGivenUp()
    {
        var key = ClusterKey.Generate();
        // The call's deadline allows 1 s plus the transfer at 1 MB/s, about 18 s.
        await using var w = new FakeWorker(key, FakeWorker.Honest, stallUploads: TimeSpan.FromSeconds(22));
        await using var cluster = await ConnectAsync(w, key);
        var raw = Block(16 << 20); // far more than the socket buffers hold
        var c = await Within(cluster.BlockCompressor(shipSymmetric: true).CompressAsync(PipelineSpec.Parse("zstd(level=1)", Reg), raw, new CodecContext { Token = Ct }), 60);
        Assert.Equal("local", c.Node);
        Assert.False(cluster.Nodes[0].Usable);
        await w.AssertNoConnectionAsync(20); // the worker notices once it reads again
    }

    [Fact]
    public async Task AnUploadCancelledMidwayClosesTheConnection()
    {
        var key = ClusterKey.Generate();
        await using var w = new FakeWorker(key, FakeWorker.Honest, stallUploads: TimeSpan.FromSeconds(3));
        await using var cluster = await Cluster.ConnectAsync([w.Endpoint], key, 0, null, Ct);
        var node = Assert.Single(cluster.Nodes);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var call = node.CompressAsync(PipelineSpec.Parse("zstd(level=1)", Reg), Block(16 << 20), cts.Token);
        await Task.Delay(500, Ct);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(call));
        // Part of a frame may be on the wire: the channel cannot be used again.
        Assert.False(node.Usable);
        await w.AssertNoConnectionAsync();
    }

    [Fact]
    public async Task UnreachableWorkersDoNotDelayTheStartOneAfterAnother()
    {
        var key = ClusterKey.Generate();
        await using var good = new FakeWorker(key, FakeWorker.Honest);
        // Listeners that accept connections but never answer the handshake.
        var silent = Enumerable.Range(0, 3).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToList();
        foreach (var l in silent) l.Start();
        try
        {
            var endpoints = silent.Select(l => $"127.0.0.1:{((IPEndPoint)l.LocalEndpoint).Port}").Append(good.Endpoint).ToList();
            var log = new List<string>();
            var sw = Stopwatch.StartNew();
            await using var cluster = await Within(Cluster.ConnectAsync(endpoints, key, 1, m => { lock (log) log.Add(m); }, Ct));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(9), $"took {sw.Elapsed}");
            Assert.Equal("fake", Assert.Single(cluster.Nodes).Name);
            Assert.Equal(3, log.Count(m => m.StartsWith("cannot use worker", StringComparison.Ordinal)));
        }
        finally
        {
            foreach (var l in silent) l.Stop();
        }
    }

    [Theory]
    [InlineData("127.0.0.1:70000")]
    [InlineData("127.0.0.1:-1")]
    [InlineData("[::1")]
    public async Task ABadWorkerAddressIsSkipped(string bad)
    {
        var key = ClusterKey.Generate();
        await using var good = new FakeWorker(key, FakeWorker.Honest);
        var log = new List<string>();
        await using var cluster = await Within(Cluster.ConnectAsync([bad, good.Endpoint], key, 1, m => { lock (log) log.Add(m); }, Ct));
        Assert.Single(cluster.Nodes);
        Assert.Contains(log, m => m.StartsWith("cannot use worker", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("pc", "pc", 46510)]
    [InlineData("pc:5000", "pc", 5000)]
    [InlineData(" pc:5000 ", "pc", 5000)]
    [InlineData("10.0.0.2:5000", "10.0.0.2", 5000)]
    [InlineData("::1", "::1", 46510)]
    [InlineData("fe80::1", "fe80::1", 46510)]
    [InlineData("[::1]:5000", "::1", 5000)]
    [InlineData("[fe80::1]", "fe80::1", 46510)]
    public void EndpointsParse(string text, string host, int port) =>
        Assert.Equal((host, port), RemoteNode.ParseEndpoint(text));

    [Theory]
    [InlineData("")]
    [InlineData("pc:0")]
    [InlineData("pc:65536")]
    [InlineData("pc:x")]
    [InlineData("[::1]:")]
    [InlineData("[::1")]
    [InlineData("a b")]
    public void BadEndpointsAreRefused(string text) =>
        Assert.Throws<FormatException>(() => RemoteNode.ParseEndpoint(text));

    [Fact]
    public async Task TheWorkerClosesAConnectionThatGoesSilent()
    {
        var key = ClusterKey.Generate();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var server = new WorkerServer(new WorkerOptions
        {
            Key = key, Port = port, Bind = IPAddress.Loopback, Slots = 1, Memory = 1L << 30, Discovery = false,
            IdleTimeout = TimeSpan.FromSeconds(1),
        });
        var run = server.RunAsync(cts.Token);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, Ct);
            await using var ch = await SecureChannel.ConnectAsync(client.GetStream(), key, "silent", Ct);
            var until = DateTime.UtcNow.AddSeconds(5);
            while (server.Stats.Connections == 0 && DateTime.UtcNow < until) await Task.Delay(20, Ct);
            Assert.Equal(1, server.Stats.Connections);
            // The coordinator sends nothing, not even heartbeats.
            until = DateTime.UtcNow.AddSeconds(10);
            while (server.Stats.Connections > 0 && DateTime.UtcNow < until) await Task.Delay(50, Ct);
            Assert.Equal(0, server.Stats.Connections);
        }
        finally
        {
            cts.Cancel();
            await run;
        }
    }
}
