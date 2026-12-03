using System.Text;
using Osmium.Core.Container;
using Osmium.Core.Distributed;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;

namespace Osmium.Core.Tests;

/// <summary>A worker's result is checked before anything trusts or decodes it; a bad one never reaches the archive.</summary>
public class ClusterResultTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly MethodRegistry Reg = MethodRegistry.Default;

    private static byte[] Block(int n = 64 << 10) =>
        Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, n / 24 + 1).Select(i => $"cluster block line {i % 97,5}\n")))[..n];

    /// <summary>Ships one block to the fake worker (no local slots, so the cluster must try the worker first).</summary>
    private sealed record NodeState(bool Usable, bool Quarantined);

    private static async Task<(CompressedBlock Block, NodeState Node)> ShipAsync(FakeWorker w, ClusterKey key, PipelineSpec spec, byte[] raw)
    {
        await using var cluster = await Cluster.ConnectAsync([w.Endpoint], key, 0, null, Ct);
        var node = Assert.Single(cluster.Nodes);
        var c = await cluster.BlockCompressor(shipSymmetric: true).CompressAsync(spec, raw, new CodecContext { Token = Ct });
        Assert.Equal(raw, PipelineExecutor.Decode(c.Descriptor, c.Payload, CodecContext.None));
        Assert.True(c.Descriptor.Spec.Equals(spec));
        return (c, new NodeState(node.Usable, node.Quarantined));
    }

    [Fact]
    public async Task AnHonestWorkersBlockIsUsed()
    {
        var key = ClusterKey.Generate();
        await using var w = new FakeWorker(key, FakeWorker.Honest);
        var (c, node) = await ShipAsync(w, key, PipelineSpec.Parse("lzma(dict=1M)", Reg), Block());
        Assert.Equal("fake", c.Node);
        Assert.True(node.Usable);
    }

    [Fact]
    public async Task ABlockWithAnotherPipelineIsRefusedAndCompressedLocally()
    {
        var key = ClusterKey.Generate();
        await using var w = new FakeWorker(key, async (ch, t, ct) =>
        {
            var (d, p) = PipelineExecutor.Encode(PipelineSpec.Parse("zstd(level=1)", Reg), t.Input, CodecContext.None);
            await FakeWorker.SendBlockAsync(ch, t.Id, d, p, ct);
        });
        var (c, node) = await ShipAsync(w, key, PipelineSpec.Parse("lzma(dict=1M)", Reg), Block());
        Assert.Equal("local", c.Node);
        Assert.True(node.Quarantined);
    }

    [Fact]
    public async Task ABlockThatDecodesToOtherBytesIsRefused()
    {
        var key = ClusterKey.Generate();
        await using var w = new FakeWorker(key, async (ch, t, ct) =>
        {
            var other = t.Input.ToArray();
            other[100] ^= 1;
            var (d, p) = PipelineExecutor.Encode(t.Specs[0], other, CodecContext.None);
            await FakeWorker.SendBlockAsync(ch, t.Id, d, p, ct);
        });
        var (c, node) = await ShipAsync(w, key, PipelineSpec.Parse("lzma(dict=1M)", Reg), Block());
        Assert.Equal("local", c.Node);
        Assert.True(node.Quarantined);
    }

    [Theory]
    [InlineData(1L << 30)]          // a 1 GiB stage for a 64 KiB block: refused before anything is allocated
    [InlineData((64 << 10) - 1)]    // the first stage must be exactly the block
    public async Task ABlockDeclaringAnotherSizeIsRefusedBeforeDecoding(long declared)
    {
        var key = ClusterKey.Generate();
        await using var w = new FakeWorker(key, async (ch, t, ct) =>
        {
            var (d, p) = PipelineExecutor.Encode(t.Specs[0], t.Input, CodecContext.None);
            await FakeWorker.SendBlockAsync(ch, t.Id, d with { InputSizes = [declared] }, p, ct);
        });
        var (c, node) = await ShipAsync(w, key, PipelineSpec.Parse("lzma(dict=1M)", Reg), Block());
        Assert.Equal("local", c.Node);
        Assert.True(node.Quarantined);
    }

    [Fact]
    public async Task AFilterStageOfAnotherSizeIsRefused()
    {
        var key = ClusterKey.Generate();
        var spec = PipelineSpec.Parse("delta(stride=2)+lzma(dict=1M)", Reg);
        await using var w = new FakeWorker(key, async (ch, t, ct) =>
        {
            var (d, p) = PipelineExecutor.Encode(t.Specs[0], t.Input, CodecContext.None);
            await FakeWorker.SendBlockAsync(ch, t.Id, d with { InputSizes = [d.InputSizes[0], 1L << 29] }, p, ct);
        });
        var (c, node) = await ShipAsync(w, key, spec, Block());
        Assert.Equal("local", c.Node);
        Assert.True(node.Quarantined);
    }

    [Fact]
    public async Task AResultLargerThanTheBlockCanNeedIsCutOffWhileReceiving()
    {
        var key = ClusterKey.Generate();
        await using var w = new FakeWorker(key, async (ch, t, ct) =>
        {
            var (d, p) = PipelineExecutor.Encode(t.Specs[0], t.Input, CodecContext.None);
            // An honest payload followed by far more bytes than any block of this size can need.
            await FakeWorker.SendBlockAsync(ch, t.Id, d, [.. p, .. new byte[t.Input.Length * 4]], ct);
        });
        var (c, node) = await ShipAsync(w, key, PipelineSpec.Parse("lzma(dict=1M)", Reg), Block());
        Assert.Equal("local", c.Node);
        Assert.False(node.Usable);
    }

    [Fact]
    public async Task AnUnreadableDescriptorIsRefused()
    {
        var key = ClusterKey.Generate();
        await using var w = new FakeWorker(key, async (ch, t, ct) =>
            await FakeWorker.SendBlockAsync(ch, t.Id, [1, 200, 200, 3], new byte[16], ct));
        var (c, node) = await ShipAsync(w, key, PipelineSpec.Parse("lzma(dict=1M)", Reg), Block());
        Assert.Equal("local", c.Node);
        Assert.True(node.Quarantined);
    }

    // ------------------------------------------------------------------ trials

    private static List<PipelineSpec> TrialSpecs() =>
        Enumerable.Range(1, 19).Select(l => PipelineSpec.Parse($"zstd(level={l})", Reg))
            .Concat(new[] { "lzma(dict=64K)", "lzma(dict=256K)", "lzma(dict=1M)", "delta(stride=2)+zstd(level=3)", "delta(stride=4)+zstd(level=3)" }
                .Select(s => PipelineSpec.Parse(s, Reg)))
            .ToList();

    private static async Task<(long[] Sizes, NodeState Node)> TrialsAsync(FakeWorker w, ClusterKey key, IReadOnlyList<PipelineSpec> specs, byte[] sample, double rate)
    {
        await using var cluster = await Cluster.ConnectAsync([w.Endpoint], key, 0, null, Ct);
        var node = Assert.Single(cluster.Nodes);
        var sizes = await cluster.TrialRunner(new MemoryGate(1L << 30), rate).RunAsync(specs, sample, Ct);
        return (sizes, new NodeState(node.Usable, node.Quarantined));
    }

    private static Task<long[]> LocalTrials(IReadOnlyList<PipelineSpec> specs, byte[] sample) =>
        new LocalTrialRunner(2, new MemoryGate(1L << 30)).RunAsync(specs, sample, Ct);

    [Fact]
    public async Task HonestTrialsAreUsed()
    {
        var key = ClusterKey.Generate();
        var specs = TrialSpecs();
        var sample = Block(16 << 10);
        await using var w = new FakeWorker(key, FakeWorker.Honest);
        var (sizes, node) = await TrialsAsync(w, key, specs, sample, 0.5);
        Assert.Equal(await LocalTrials(specs, sample), sizes);
        Assert.False(node.Quarantined);
        Assert.NotEmpty(w.Received);
    }

    [Fact]
    public async Task SpotChecksCannotBePredictedFromTheSpec()
    {
        // The worker lies only about the specs a check chosen from the spec's public hash would never look at. With
        // the checks drawn at random, half of 24 lies go unnoticed with a chance of one in 16 million.
        var key = ClusterKey.Generate();
        var specs = TrialSpecs();
        var sample = Block(16 << 10);
        await using var w = new FakeWorker(key, async (ch, t, ct) =>
        {
            var sizes = t.Specs.Select(s => PipelineExecutor.TrialSize(s, t.Input, CodecContext.None) + (s.Hash % 1000 >= 500 ? 1 : 0)).ToList();
            await FakeWorker.SendTrialsAsync(ch, t.Id, sizes, ct);
        });
        var (result, node) = await TrialsAsync(w, key, specs, sample, 0.5);
        Assert.True(node.Quarantined);
        Assert.Equal(await LocalTrials(specs, sample), result);
    }

    [Fact]
    public async Task ImpossibleTrialSizesQuarantineTheWorker()
    {
        var key = ClusterKey.Generate();
        var specs = TrialSpecs();
        var sample = Block(16 << 10);
        await using var w = new FakeWorker(key, async (ch, t, ct) =>
            await FakeWorker.SendTrialsAsync(ch, t.Id, t.Specs.Select((_, i) => i == 0 ? -5L : 100L).ToList(), ct));
        var (result, node) = await TrialsAsync(w, key, specs, sample, 0);
        Assert.True(node.Quarantined);
        Assert.Equal(await LocalTrials(specs, sample), result);
    }

    [Fact]
    public async Task AFailedTrialOnTheWorkerIsAFailureNotALie()
    {
        // The worker could not run the first trial (out of memory, for example): that trial runs here instead, and
        // the worker stays in use.
        var key = ClusterKey.Generate();
        var specs = TrialSpecs();
        var sample = Block(16 << 10);
        await using var w = new FakeWorker(key, async (ch, t, ct) =>
        {
            var sizes = t.Specs.Select((s, i) => i == 0 ? -1 : PipelineExecutor.TrialSize(s, t.Input, CodecContext.None)).ToList();
            await FakeWorker.SendTrialsAsync(ch, t.Id, sizes, ct);
        });
        var (result, node) = await TrialsAsync(w, key, specs, sample, 1.0);
        Assert.False(node.Quarantined);
        Assert.Equal(await LocalTrials(specs, sample), result);
    }
}
