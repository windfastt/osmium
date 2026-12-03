using Osmium.Core.Container;
using Osmium.Core.Distributed;
using Osmium.Core.Planning;

namespace Osmium.Cli;

/// <summary>Connects to workers for a compression job (--workers host:port,…|auto --cluster-key OSM1-…).</summary>
internal sealed class ClusterSetup : IAsyncDisposable
{
    private readonly Cluster _cluster;
    public ITrialRunner Trials { get; }
    public IBlockCompressor Compressor { get; }
    public int ExtraSlots => _cluster.RemoteSlots;

    private ClusterSetup(Cluster c, long budget, bool shipSymmetric)
    {
        _cluster = c;
        Trials = c.TrialRunner(new MemoryGate(budget));
        Compressor = c.BlockCompressor(shipSymmetric);
    }

    /// <param name="encrypted">The archive will be encrypted, whichever way its password came (an option, or the prompt
    /// of --encrypt): remote workers would see its plaintext, so they are used only with --allow-remote-encrypted.</param>
    public static async Task<ClusterSetup?> CreateAsync(Args a, PlanOptions po, bool encrypted, CancellationToken ct)
    {
        var spec = a.Get("workers");
        if (string.IsNullOrWhiteSpace(spec)) return null;
        var keyText = a.Get("cluster-key") ?? Environment.GetEnvironmentVariable("OSMIUM_CLUSTER_KEY")
            ?? throw new ArgumentException("--workers needs --cluster-key (or OSMIUM_CLUSTER_KEY). Create one with 'osmium keygen'.");
        if (encrypted && !a.Has("allow-remote-encrypted"))
        {
            Console.Error.WriteLine("note: remote workers are disabled for encrypted archives (they would see plaintext). Use --allow-remote-encrypted to override.");
            return null;
        }
        using var key = ClusterKey.Parse(keyText);
        bool quiet = a.Has("quiet") || a.Has("q");
        Action<string> say = quiet ? _ => { } : Console.WriteLine;
        var endpoints = new List<string>();
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                List<DiscoveredWorker> found;
                try { found = await Discovery.ProbeAsync(key, TimeSpan.FromSeconds(1.5), ct); }
                catch (System.Net.Sockets.SocketException e)
                {
                    // No network to search on (or one that refuses broadcasts): no workers, and the run goes on locally.
                    Console.Error.WriteLine("warning: workers could not be searched for: " + e.Message);
                    found = [];
                }
                say($"discovery: {found.Count} worker(s) found" + (found.Count > 0 ? ": " + string.Join(", ", found.Select(f => $"{f.Name}@{f.Endpoint}")) : ""));
                endpoints.AddRange(found.Select(f => f.Endpoint));
            }
            else endpoints.Add(part);
        }
        var cluster = await Cluster.ConnectAsync(endpoints, key, po.Threads, s => say("cluster: " + s), ct);
        if (cluster.Nodes.Count == 0) { say("cluster: no usable workers; running locally"); return null; }
        return new ClusterSetup(cluster, po.MemoryBudget, a.Has("ship-symmetric"));
    }

    public ValueTask DisposeAsync() => _cluster.DisposeAsync();
}

internal static class WorkerCommand
{
    public static int KeyGen()
    {
        Console.WriteLine(ClusterKey.Generate());
        Console.Error.WriteLine("Share this key with every machine in the cluster (osmium worker --key … / osmium a … --cluster-key …).");
        Console.Error.WriteLine("Anyone with the key can send this machine work and will see the data being compressed.");
        return 0;
    }

    public static async Task<int> RunAsync(Args a, CancellationToken ct)
    {
        // A worker is only useful with the key the other PCs already use: a fresh random key on every start (the
        // old behaviour) was never saved and matched nobody.
        var keyText = a.Get("key") ?? Environment.GetEnvironmentVariable("OSMIUM_CLUSTER_KEY");
        if (string.IsNullOrWhiteSpace(keyText))
            throw new ArgumentException(
                "osmium worker needs the cluster key that your other PCs use. Create one with 'osmium keygen' " +
                "(or copy it from the Cluster page of the Osmium app), then run: osmium worker --key OSM1-… " +
                "(or set OSMIUM_CLUSTER_KEY).");
        using var key = ClusterKey.Parse(keyText);
        var server = new WorkerServer(new WorkerOptions
        {
            Key = key,
            Port = a.Int("port", Protocol.DefaultPort),
            Bind = a.Get("bind") is { } bind
                ? System.Net.IPAddress.TryParse(bind, out var address) ? address : throw new ArgumentException($"--bind needs an IP address of this PC, not '{bind}'.")
                : System.Net.IPAddress.Any,
            Slots = a.Int("slots", Environment.ProcessorCount),
            Memory = a.Size("mem", MemoryBudgets.Default()),
            Name = a.Get("name", Environment.MachineName),
            Discovery = !a.Has("no-discovery"),
            Log = s => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {s}"),
        });
        await server.RunAsync(ct);
        return 0;
    }
}
