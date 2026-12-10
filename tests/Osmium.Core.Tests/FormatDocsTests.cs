using System.Text.RegularExpressions;
using Osmium.Core.Container;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;

namespace Osmium.Core.Tests;

/// <summary>What CONTRIBUTING.md, docs/FORMAT.md and docs/BLUEPRINT.md say about the format matches what the code
/// writes and does.</summary>
public class FormatDocsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Osmium.sln"))) return dir.FullName;
        throw new InvalidOperationException("Osmium.sln was not found above " + AppContext.BaseDirectory);
    }

    /// <summary>The file's text with every run of white space (line breaks included) as one space.</summary>
    private static string Flat(params string[] segments) =>
        Regex.Replace(File.ReadAllText(Path.Combine([RepoRoot(), .. segments])), @"\s+", " ");

    private static string Range(IEnumerable<IMethod> methods)
    {
        var ids = methods.Where(m => m.Id < 128).Select(m => m.Id).Order().ToList();
        Assert.Equal(Enumerable.Range(ids[0], ids.Count), ids); // the stable ids have no gaps
        return $"{ids[0]}–{ids[^1]}";
    }

    [Fact]
    public void ContributingNamesTheMethodIdsAndTheContainerVersionArchivesCarry()
    {
        string text = Flat("CONTRIBUTING.md");
        Assert.Contains($"Codec ids {Range(MethodRegistry.Default.Codecs)} and filter ids {Range(MethodRegistry.Default.Filters)} are stored in archives.", text, StringComparison.Ordinal);
        Assert.Contains($"The `.osa` format is version {Osa.Major}.{Osa.Minor} (1.0 in archives of Osmium 0.1.x)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FormatListsExactlyTheMetadataKeysWrittenToArchives()
    {
        using var t = new TempDir();
        string input = Path.Combine(t.Path, "in");
        Directory.CreateDirectory(input);
        File.WriteAllText(Path.Combine(input, "a.txt"), string.Concat(Enumerable.Repeat("metadata keys\n", 200)));
        var plan = await new Planner(new PlanOptions { Profile = Profile.ByName("fast"), MemoryBudget = 1L << 30 }).BuildAsync(Scanner.Scan([input], ct: Ct), Ct);
        string archive = (await ArchiveBuilder.BuildAsync(plan, new BuildOptions { OutputPath = Path.Combine(t.Path, "a.osa"), MemoryBudget = 1L << 30 }, Ct)).Path;
        HashSet<string> written;
        using (var r = OsaReader.Open(archive)) written = [.. r.Index.Metadata.Keys];
        Assert.Contains(ArchiveIndex.CreatorKey, written);
        // A small archive has no spare copies; the key that places them is written with them.
        written.Add(ArchiveIndex.SparesKey);

        string format = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "FORMAT.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
        int start = format.IndexOf("\nvarint metaCount", StringComparison.Ordinal);
        Assert.True(start >= 0, "FORMAT.md has no metaCount line");
        string block = format[start..format.IndexOf("\n```", start, StringComparison.Ordinal)];
        var documented = Regex.Matches(block, "\"(\\w+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(written.Order(), documented.Order());
    }

    [Fact]
    public void BlueprintDescribesTheStoreFallbackAndTheRemoteBlockCheckAsTheCodeDoes()
    {
        string text = Flat("docs", "BLUEPRINT.md");
        // ArchiveBuilder stores a whole block whose pipeline output is not smaller; Cluster compares decoded bytes.
        Assert.DoesNotContain("Any stage whose output is not smaller than its input falls back to Store", text, StringComparison.Ordinal);
        Assert.Contains("A block whose pipeline output is not smaller than the block itself is stored whole with Store", text, StringComparison.Ordinal);
        Assert.DoesNotContain("checked against the SHA-256 of the raw block", text, StringComparison.Ordinal);
        Assert.Contains("every remote block is decoded locally and its decoded bytes compared with the raw block, byte for byte", text, StringComparison.Ordinal);
    }
}
