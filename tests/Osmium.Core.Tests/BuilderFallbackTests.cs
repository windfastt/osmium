using Osmium.Core.Container;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using static Osmium.Core.Tests.PlannerFixtures;

namespace Osmium.Core.Tests;

/// <summary>A block a pipeline cannot hold, or a file that cannot be read for chunking, never fails the whole job.</summary>
public class BuilderFallbackTests
{
    [Fact]
    public async Task AFilterThatGrowsABlockPastTheLimitGivesWayToTheCodecAlone()
    {
        using var t = new TempDir();
        string dir = t.Sub("in");
        Directory.CreateDirectory(dir);
        var data = Synthetic.Text(64 << 10, seed: 4);
        File.WriteAllBytes(Path.Combine(dir, "a.txt"), data);
        var plan = await new Planner(Options(Profile.Balanced, null) with { ForcedPipeline = "delta(stride=1)+lzma(dict=1M)" })
            .BuildAsync(Scanner.Scan([dir], ct: Ct), Ct);
        Assert.Equal("delta", Assert.Single(plan.Groups).Spec!.Filters.Single().Method.Name);

        // Every stage input above the block's own size is past the (lowered) limit, so the delta stage's output is.
        BlockLimits.TestWriteLimit.Value = data.Length - 1;
        BuildResult r;
        try { r = await ArchiveBuilder.BuildAsync(plan, new BuildOptions { OutputPath = t.Sub("a.osa"), MemoryBudget = 2L << 30 }, Ct); }
        finally { BlockLimits.TestWriteLimit.Value = null; }

        Assert.Contains(r.Warnings, w => w.Contains("past the") && w.Contains("block limit"));
        using var reader = OsaReader.Open(r.Path);
        var spec = reader.Blocks.Select(b => b.Descriptor.Spec).Single();
        Assert.Empty(spec.Filters);
        var res = Extractor.Extract(reader, t.Sub("out"), null, null, null, Ct);
        Assert.Empty(res.Errors);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(t.Sub("out"), "in", "a.txt")));
    }

    [Fact]
    public async Task AFileThatCannotBeChunkedIsLeftOutWithAWarning()
    {
        using var t = new TempDir();
        string dir = t.Sub("in");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "a.bin"), Synthetic.Text(100_000, seed: 5));
        File.WriteAllBytes(Path.Combine(dir, "b.bin"), Synthetic.Text(100_000, seed: 6));
        var scan = Scanner.Scan([dir], ct: Ct);
        // Store analyses nothing, so chunking is the first read: b.bin is gone by then.
        File.Delete(Path.Combine(dir, "b.bin"));
        var plan = await new Planner(Options(Profile.Store, null) with { Dedup = DedupMode.Chunks }).BuildAsync(scan, Ct);

        Assert.Equal(["in/a.bin"], plan.Files.Select(f => f.Src.RelPath));
        Assert.Contains(plan.Warnings, w => w.StartsWith("in/b.bin: cannot read", StringComparison.Ordinal));
        var r = await ArchiveBuilder.BuildAsync(plan, new BuildOptions { OutputPath = t.Sub("a.osa"), MemoryBudget = 2L << 30 }, Ct);
        using var reader = OsaReader.Open(r.Path);
        Assert.Equal(0, Extractor.Test(reader, null, Ct).FilesFailed);
    }
}
