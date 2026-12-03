using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Osmium.Core.Distributed;
using Osmium.Core.IO;

namespace Osmium.Core.Tests;

/// <summary>LAN discovery on a private port: forged, replayed or self answers are ignored, and what it returns is capped.</summary>
public class ClusterDiscoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1.5);

    private static int FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    private static byte[] Mac(ClusterKey key, ReadOnlySpan<byte> data) => HMACSHA256.HashData(key.DiscoveryKey, data)[..16];

    private static byte[] Signed(ClusterKey key, byte[] body) => [.. body, .. Mac(key, body)];

    private static byte[] Reply(ClusterKey key, ReadOnlySpan<byte> nonce, int tcpPort, string name, byte[]? id) =>
        Signed(key, new BlobWriter().Raw("OSMD"u8).B(1).B(2).Raw(key.Tag).Raw(nonce).U((ulong)tcpPort).Str(name).U(4).Raw(id ?? []).ToArray());

    private static byte[] Probe(ClusterKey key, long unixSeconds) =>
        Signed(key, new BlobWriter().Raw("OSMD"u8).B(1).B(1).Raw(key.Tag).Raw(RandomNumberGenerator.GetBytes(16)).U64((ulong)unixSeconds).ToArray());

    /// <summary>A responder on 127.0.0.1:<paramref name="port"/> that answers the first probe with what
    /// <paramref name="answer"/> sends, from sockets of its choosing.</summary>
    private static Task FakeResponderAsync(ClusterKey key, int port, Func<byte[], IPEndPoint, Task> answer)
    {
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
        return Task.Run(async () =>
        {
            using var _ = udp;
            var res = await udp.ReceiveAsync(Ct);
            var nonce = res.Buffer.AsSpan(4 + 2 + 8, 16).ToArray();
            await answer(nonce, res.RemoteEndPoint);
        }, Ct);
    }

    [Fact]
    public async Task OneEndpointPerWorkerEvenWhenItsReplyComesFromSeveralAddresses()
    {
        var key = ClusterKey.Generate();
        int port = FreeUdpPort();
        var id = RandomNumberGenerator.GetBytes(16);
        var responder = FakeResponderAsync(key, port, async (nonce, to) =>
        {
            var reply = Reply(key, nonce, 46510, "pc", id);
            foreach (var from in new[] { IPAddress.Loopback, IPAddress.Parse("127.0.0.2") })
            {
                using var s = new UdpClient(new IPEndPoint(from, 0));
                await s.SendAsync(reply, to, Ct);
            }
        });
        var found = await Discovery.ProbeAsync(key, Wait, Ct, port);
        await responder;
        Assert.Single(found);
    }

    [Fact]
    public async Task TheNumberOfWorkersTakenFromRepliesIsCapped()
    {
        var key = ClusterKey.Generate();
        int port = FreeUdpPort();
        var responder = FakeResponderAsync(key, port, async (nonce, to) =>
        {
            using var s = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            for (int i = 0; i < Discovery.MaxWorkers + 10; i++)
                await s.SendAsync(Reply(key, nonce, 20000 + i, $"pc{i}", RandomNumberGenerator.GetBytes(16)), to, Ct);
        });
        var found = await Discovery.ProbeAsync(key, Wait, Ct, port);
        await responder;
        Assert.Equal(Discovery.MaxWorkers, found.Count);
    }

    [Fact]
    public async Task RepliesWithABadMacOrAnotherNonceAreIgnored()
    {
        var key = ClusterKey.Generate();
        int port = FreeUdpPort();
        var responder = FakeResponderAsync(key, port, async (nonce, to) =>
        {
            using var s = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var bad = Reply(key, nonce, 46510, "forged", RandomNumberGenerator.GetBytes(16));
            bad[^1] ^= 1;
            await s.SendAsync(bad, to, Ct);
            await s.SendAsync(Reply(key, RandomNumberGenerator.GetBytes(16), 46511, "replayed", RandomNumberGenerator.GetBytes(16)), to, Ct);
            using var other = ClusterKey.Generate();
            await s.SendAsync(Reply(other, nonce, 46512, "other cluster", RandomNumberGenerator.GetBytes(16)), to, Ct);
        });
        var found = await Discovery.ProbeAsync(key, Wait, Ct, port);
        await responder;
        Assert.Empty(found);
    }

    [Fact]
    public async Task AWorkerAnswersOnlyFreshAuthenticProbes()
    {
        var key = ClusterKey.Generate();
        int port = FreeUdpPort();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var respond = Discovery.RespondAsync(key, 46510, "w", 2, null, cts.Token, IPAddress.Loopback, port, RandomNumberGenerator.GetBytes(16));
        try
        {
            using var s = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var to = new IPEndPoint(IPAddress.Loopback, port);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            async Task<bool> Answered(byte[] probe)
            {
                await s.SendAsync(probe, to, Ct);
                using var t = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                t.CancelAfter(TimeSpan.FromMilliseconds(700));
                try { await s.ReceiveAsync(t.Token); return true; }
                catch (OperationCanceledException) when (!Ct.IsCancellationRequested) { return false; }
            }

            var badMac = Probe(key, now);
            badMac[^1] ^= 1;
            Assert.False(await Answered(badMac));
            Assert.False(await Answered(Probe(key, now - 3600)));
            var fresh = Probe(key, now);
            Assert.True(await Answered(fresh));
            Assert.False(await Answered(fresh)); // a replay
        }
        finally
        {
            cts.Cancel();
            await respond;
        }
    }

    [Fact]
    public async Task ThisProcesssOwnWorkerIsNotRecruited()
    {
        var key = ClusterKey.Generate();
        int port = FreeUdpPort();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var server = new WorkerServer(new WorkerOptions
        {
            Key = key, Port = 0, Bind = IPAddress.Loopback, Slots = 1, Memory = 1L << 30, DiscoveryPort = port,
        });
        var run = server.RunAsync(cts.Token);
        try
        {
            Assert.Empty(await Discovery.ProbeAsync(key, Wait, Ct, port));
        }
        finally
        {
            cts.Cancel();
            await run;
        }
    }

    /// <summary>Sends a fresh probe from a new socket and says whether an answer came within 700 ms.</summary>
    private static async Task<bool> AnsweredAsync(ClusterKey key, IPEndPoint to)
    {
        using var s = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await s.SendAsync(Probe(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), to, Ct);
        using var t = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        t.CancelAfter(TimeSpan.FromMilliseconds(700));
        try
        {
            await s.ReceiveAsync(t.Token);
            return true;
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested) { return false; }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset) { return false; }
    }

    [Fact]
    public async Task AWorkerBoundToOneAddressAnswersOnlyThere()
    {
        var key = ClusterKey.Generate();
        int port = FreeUdpPort();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var respond = Discovery.RespondAsync(key, 46510, "w", 2, null, cts.Token, IPAddress.Loopback, port, RandomNumberGenerator.GetBytes(16));
        try
        {
            // Elsewhere on the loopback range: no answer. Windows reports the probe that reached no listener as a
            // reset (socket error 10054) on this socket's next receive; that is no answer either.
            Assert.False(await AnsweredAsync(key, new IPEndPoint(IPAddress.Parse("127.0.0.2"), port)));
            // On the bound address: an answer.
            Assert.True(await AnsweredAsync(key, new IPEndPoint(IPAddress.Loopback, port)));
        }
        finally
        {
            cts.Cancel();
            await respond;
        }
    }

    [Fact]
    public async Task AnUnansweredProbeOnWindowsDoesNotFail()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(),
            "Windows reports an ICMP port-unreachable as socket error 10054 on the next UDP receive; other systems do not.");
        // Nothing listens on this port, so the probe to 127.0.0.1 comes back as port-unreachable.
        var found = await Discovery.ProbeAsync(ClusterKey.Generate(), Wait, Ct, FreeUdpPort());
        Assert.Empty(found);
    }
}
