using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Osmium.Core.IO;

namespace Osmium.Core.Distributed;

public sealed record DiscoveredWorker(string Endpoint, string Name, int Slots);

/// <summary>
/// LAN discovery over UDP. Probes and answers carry the cluster tag, a timestamp, a nonce and an HMAC under a key
/// derived from the pairing key, so workers only answer members of their own cluster and replays are rejected.
/// Each answer carries the worker's random id for this run: a worker is listed once however many addresses its
/// answer arrives from, and the workers of this very process are never listed.
/// </summary>
public static class Discovery
{
    /// <summary>The most workers one probe lists.</summary>
    public const int MaxWorkers = 32;

    /// <summary>Ids of the workers running in this process.</summary>
    private static readonly ConcurrentDictionary<string, byte> OwnWorkers = new();

    private static byte[] Mac(ClusterKey key, ReadOnlySpan<byte> data) => HMACSHA256.HashData(key.DiscoveryKey, data)[..16];

    /// <param name="port">The UDP port workers listen on (<see cref="Protocol.DiscoveryPort"/>).</param>
    public static async Task<List<DiscoveredWorker>> ProbeAsync(ClusterKey key, TimeSpan wait, CancellationToken ct, int port = Protocol.DiscoveryPort)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        IgnoreConnectionResets(udp);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        var nonce = RandomNumberGenerator.GetBytes(16);
        var body = new BlobWriter().Raw("OSMD"u8).B(1).B(1).Raw(key.Tag).Raw(nonce).U64((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToArray();
        var probe = body.Concat(Mac(key, body)).ToArray();
        foreach (var target in BroadcastAddresses())
            try { await udp.SendAsync(probe, new IPEndPoint(target, port), ct); } catch (SocketException) { }

        var found = new Dictionary<string, DiscoveredWorker>();
        var ids = new HashSet<string>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try
        {
            while (found.Count < MaxWorkers)
            {
                UdpReceiveResult res;
                // Windows reports a probe that reached no listener as a reset (error 10054) on the next receive.
                try { res = await udp.ReceiveAsync(timeout.Token); }
                catch (SocketException) { continue; }
                var b = res.Buffer;
                if (b.Length < 16 + 8) continue;
                var data = b.AsSpan(0, b.Length - 16);
                if (!CryptographicOperations.FixedTimeEquals(Mac(key, data), b.AsSpan(b.Length - 16))) continue;
                var r = new BlobReader(data);
                if (!r.Raw(4).SequenceEqual("OSMD"u8) || r.B() != 1 || r.B() != 2) continue;
                if (!r.Raw(8).SequenceEqual(key.Tag) || !r.Raw(16).SequenceEqual(nonce)) continue;
                int tcpPort = r.Int(65535);
                string name = r.Str(128);
                int slots = r.Int(4096);
                if (r.Remaining != 16) continue;
                string id = Convert.ToHexString(r.Raw(16));
                if (OwnWorkers.ContainsKey(id) || !ids.Add(id)) continue;
                var address = res.RemoteEndPoint.Address;
                var ep = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]:{tcpPort}" : $"{address}:{tcpPort}";
                found[ep] = new DiscoveredWorker(ep, name, slots);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return found.Values.ToList();
    }

    /// <summary>Answers probes of members of the cluster until <paramref name="ct"/> ends.</summary>
    /// <param name="bind">The address to listen on; null or Any for all.</param>
    /// <param name="workerId">This worker's random id for the run, sent in every answer.</param>
    public static async Task RespondAsync(ClusterKey key, int tcpPort, string name, int slots, Action<string>? log, CancellationToken ct,
        IPAddress? bind = null, int port = Protocol.DiscoveryPort, byte[]? workerId = null)
    {
        var id = workerId ?? RandomNumberGenerator.GetBytes(16);
        if (id.Length != 16) throw new ArgumentException("A worker id has 16 bytes.", nameof(workerId));
        string idText = Convert.ToHexString(id);
        UdpClient udp;
        try
        {
            udp = new UdpClient(new IPEndPoint(bind ?? IPAddress.Any, port));
            IgnoreConnectionResets(udp);
        }
        catch (SocketException e) { log?.Invoke($"discovery disabled: {e.Message}"); return; }
        OwnWorkers[idText] = 0;
        using (udp)
        try
        {
            var seen = new ConcurrentDictionary<string, DateTime>();
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult res;
                try { res = await udp.ReceiveAsync(ct); }
                catch (OperationCanceledException) { return; }
                catch (SocketException) { continue; }
                var b = res.Buffer;
                if (b.Length != 4 + 2 + 8 + 16 + 8 + 16) continue;
                var data = b.AsSpan(0, b.Length - 16);
                if (!CryptographicOperations.FixedTimeEquals(Mac(key, data), b.AsSpan(b.Length - 16))) continue;
                var r = new BlobReader(data);
                if (!r.Raw(4).SequenceEqual("OSMD"u8) || r.B() != 1 || r.B() != 1) continue;
                if (!r.Raw(8).SequenceEqual(key.Tag)) continue;
                var nonce = r.Raw(16).ToArray();
                long ts = (long)r.U64();
                if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > 300) continue;
                string nk = Convert.ToHexString(nonce);
                if (!seen.TryAdd(nk, DateTime.UtcNow)) continue; // replay
                foreach (var old in seen.Where(kv => (DateTime.UtcNow - kv.Value).TotalMinutes > 10).Select(kv => kv.Key).ToList()) seen.TryRemove(old, out _);
                var body = new BlobWriter().Raw("OSMD"u8).B(1).B(2).Raw(key.Tag).Raw(nonce).U((ulong)tcpPort).Str(name).U((ulong)slots).Raw(id).ToArray();
                try { await udp.SendAsync(body.Concat(Mac(key, body)).ToArray(), res.RemoteEndPoint, ct); } catch (SocketException) { }
            }
        }
        finally { OwnWorkers.TryRemove(idText, out _); }
    }

    /// <summary>On Windows, stops an ICMP port-unreachable from failing the next receive of a UDP socket.</summary>
    private static void IgnoreConnectionResets(UdpClient udp)
    {
        if (!OperatingSystem.IsWindows()) return;
        const int SioUdpConnReset = unchecked((int)0x9800000C);
        try { udp.Client.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); }
        catch (SocketException) { }
    }

    private static IEnumerable<IPAddress> BroadcastAddresses()
    {
        yield return IPAddress.Broadcast;
        yield return IPAddress.Loopback;
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); } catch (NetworkInformationException) { yield break; }
        foreach (var nic in nics.Where(n => n.OperationalStatus == OperationalStatus.Up))
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                var bc = new byte[4];
                for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                yield return new IPAddress(bc);
            }
    }
}
