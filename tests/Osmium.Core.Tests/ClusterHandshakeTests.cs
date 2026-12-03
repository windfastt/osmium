using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Osmium.Core.Distributed;
using Osmium.Core.IO;

namespace Osmium.Core.Tests;

/// <summary>The cluster handshake: what a peer without the key, or a peer of an older version, can and cannot do.</summary>
public class ClusterHandshakeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<T> WithWorkerAsync<T>(ClusterKey key, Func<int, WorkerServer, Task<T>> body, int slots = 2, long memory = 1L << 30, string name = "worker")
    {
        int port = FreePort();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var server = new WorkerServer(new WorkerOptions { Key = key, Port = port, Bind = IPAddress.Loopback, Slots = slots, Memory = memory, Name = name, Discovery = false });
        var run = server.RunAsync(cts.Token);
        try { return await body(port, server); }
        finally
        {
            cts.Cancel();
            await run;
        }
    }

    private static async Task WritePlainAsync(Stream s, byte[] payload)
    {
        var len = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, payload.Length);
        await s.WriteAsync(len, Ct);
        await s.WriteAsync(payload, Ct);
    }

    private static async Task<byte[]> ReadPlainAsync(Stream s)
    {
        var len = new byte[4];
        await s.ReadExactlyAsync(len, Ct);
        var b = new byte[BinaryPrimitives.ReadInt32LittleEndian(len)];
        await s.ReadExactlyAsync(b, Ct);
        return b;
    }

    /// <summary>A hello in the layout of cluster protocol 1 (Osmium 0.1.x and 0.2 before version 2).</summary>
    private static byte[] Version1Hello(ClusterKey key, string name, int slots, long mem)
    {
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return new BlobWriter().Raw("OSM1"u8).U(1).Raw(Protocol.EngineFingerprint()).Raw(RandomNumberGenerator.GetBytes(32))
            .Bytes(ecdh.ExportSubjectPublicKeyInfo()).Raw(TagOf(key)).Str(name).U((ulong)slots).U((ulong)mem).ToArray();
    }

    /// <summary>The cluster identifier, which anyone on the network sees in discovery probes.</summary>
    private static byte[] TagOf(ClusterKey key) => HMACSHA256.HashData(MasterOf(key), "osmium/cluster-id"u8)[..8];

    private static byte[] MasterOf(ClusterKey key) => ClusterKey.Parse(key.ToString()).Master.ToArray();

    [Fact]
    public async Task ACoordinatorOfProtocolVersion1IsRefusedWithAReason()
    {
        var key = ClusterKey.Generate();
        var answer = await WithWorkerAsync(key, async (port, _) =>
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, Ct);
            var s = client.GetStream();
            await WritePlainAsync(s, Version1Hello(key, "old", 0, 0));
            return await ReadPlainAsync(s);
        });
        Assert.Equal(Protocol.Reject, answer[0]);
        string text = Encoding.UTF8.GetString(answer, 1, answer.Length - 1);
        Assert.Contains("protocol", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("update", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AWorkerOfProtocolVersion1IsReportedAsOlder()
    {
        // A worker of version 1 reads the hello, sees another version and closes the connection without a word.
        var key = ClusterKey.Generate();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var old = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync(Ct);
            await ReadPlainAsync(c.GetStream());
        }, Ct);
        try
        {
            var e = await Assert.ThrowsAsync<InvalidDataException>(() =>
                RemoteNode.ConnectAsync($"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", key, null, Ct));
            Assert.Contains("older version", e.Message, StringComparison.Ordinal);
            await old;
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task ARelayWithoutTheKeyCannotChangeWhatTheCoordinatorSees()
    {
        // A relay on the path appends a forged hello of its own to the coordinator's hello, and puts the same bytes in
        // front of the worker's answer. Both ends then saw the same bytes in a row; with an unframed transcript and a
        // hello read by prefix, both authenticated and the coordinator took the forged capabilities as the worker's.
        var key = ClusterKey.Generate();
        var forged = Version1Hello(key, "forged", 4096, 1L << 50);
        await WithWorkerAsync(key, async (port, _) =>
        {
            var relay = new TcpListener(IPAddress.Loopback, 0);
            relay.Start();
            var pump = Task.Run(async () =>
            {
                using var fromCoordinator = await relay.AcceptTcpClientAsync(Ct);
                using var toWorker = new TcpClient();
                await toWorker.ConnectAsync(IPAddress.Loopback, port, Ct);
                var c = fromCoordinator.GetStream();
                var w = toWorker.GetStream();
                var hello = await ReadPlainAsync(c);
                await WritePlainAsync(w, [.. hello, .. forged]);
                var challenge = await ReadPlainAsync(w);
                await WritePlainAsync(c, [.. forged, .. challenge]);
                await Task.WhenAny(c.CopyToAsync(w, Ct), w.CopyToAsync(c, Ct));
            });
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)relay.LocalEndpoint).Port, Ct);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await Assert.ThrowsAnyAsync<Exception>(async () =>
                {
                    await using var ch = await SecureChannel.ConnectAsync(client.GetStream(), key, "coordinator", timeout.Token);
                });
            }
            finally { relay.Stop(); }
            try { await pump; } catch (Exception) { }
            return 0;
        });
    }

    [Fact]
    public async Task CapabilitiesAreClampedAndSentOnlyAfterAuthentication()
    {
        var key = ClusterKey.Generate();
        await WithWorkerAsync(key, async (port, _) =>
        {
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port, Ct);
                await using var probe = await SecureChannel.ConnectAsync(client.GetStream(), key, "c", Ct);
                Assert.Equal(4096, probe.PeerSlots);
                Assert.True(probe.PeerMemory <= 1L << 44);
                Assert.Equal("big-worker", probe.PeerName);
            }
            return 0;
        }, slots: 5000, memory: long.MaxValue, name: "big-worker");
        await WithWorkerAsync(key, async (port, _) =>
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, Ct);
            var s = client.GetStream();
            using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var hello = new BlobWriter().Raw("OSM1"u8).U(Protocol.Version).Raw(Protocol.EngineFingerprint()).Raw(RandomNumberGenerator.GetBytes(32))
                .Bytes(ecdh.ExportSubjectPublicKeyInfo()).Raw(TagOf(key)).ToArray();
            await WritePlainAsync(s, hello);
            // Before authentication the worker's answer carries no name, slots or memory.
            var challenge = await ReadPlainAsync(s);
            Assert.DoesNotContain("big-worker", Encoding.UTF8.GetString(challenge), StringComparison.Ordinal);
            return 0;
        }, slots: 5000, memory: long.MaxValue, name: "big-worker");
    }

    [Theory]
    [InlineData(1)]   // trailing bytes after the hello
    [InlineData(-1)]  // a truncated key
    public async Task AHelloMustBeExact(int change)
    {
        var key = ClusterKey.Generate();
        var answer = await WithWorkerAsync(key, async (port, _) =>
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, Ct);
            var s = client.GetStream();
            using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var pub = ecdh.ExportSubjectPublicKeyInfo();
            if (change < 0) pub = pub[..^1];
            var hello = new BlobWriter().Raw("OSM1"u8).U(Protocol.Version).Raw(Protocol.EngineFingerprint()).Raw(RandomNumberGenerator.GetBytes(32))
                .Bytes(pub).Raw(TagOf(key)).ToArray();
            if (change > 0) hello = [.. hello, 0];
            await WritePlainAsync(s, hello);
            try { return await ReadPlainAsync(s); }
            catch (Exception e) when (e is EndOfStreamException or IOException) { return []; }
        });
        // Refused: no challenge comes back.
        Assert.True(answer.Length == 0 || answer[0] == Protocol.Reject);
    }

    [Fact]
    public void AKeyIsZeroedWhenDisposed()
    {
        var key = ClusterKey.Generate();
        string text = key.ToString();
        var master = key.Master;
        Assert.True(master.IndexOfAnyExcept((byte)0) >= 0);
        key.Dispose();
        Assert.True(master.IndexOfAnyExcept((byte)0) < 0);
        Assert.Throws<ObjectDisposedException>(() => key.Master.ToArray());
        Assert.Throws<ObjectDisposedException>(() => key.ToString());
        Assert.Equal(text, ClusterKey.Parse(text).ToString());
    }
}
