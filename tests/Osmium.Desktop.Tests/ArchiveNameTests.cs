using Osmium.Core.Analysis;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using Osmium.Desktop.Ipc;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Tests;

/// <summary>New archives' names, and the Compress page's preview computed as the job computes it.</summary>
public sealed class ArchiveNameTests : IDisposable
{
    private readonly string _root = TestFolder.Create("osm-names-");

    public ArchiveNameTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        TestFolder.Delete(_root);
    }

    private string File(params string[] segments)
    {
        string p = Path.Combine([_root, .. segments]);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        System.IO.File.WriteAllText(p, "x");
        return p;
    }

    [Fact]
    public void TheDatedNameUsesTheGregorianCalendarUnderEveryRegionalSetting()
    {
        string a = File("one", "a.txt"), b = File("two", "b.txt");
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ar-SA");
            int year = DateTime.Now.Year;
            Assert.StartsWith($"Archive {year}-", Path.GetFileName(InvocationCoalescer.ArchiveNameFor([a, b], ".osa")));
            string settings = Path.Combine(_root, "settings.json");
            System.IO.File.WriteAllText(settings, "{ not json");
            new SettingsStore(settings).Load();
            Assert.StartsWith($"settings.json.bad-{year}", Path.GetFileName(Assert.Single(Directory.GetFiles(_root, "settings.json.bad-*"))));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
    }

    [Fact]
    public void ZipNamesFollowTheSameRulesAndAreMadeUnique()
    {
        string report = File("report.pdf");
        Assert.Equal(Path.Combine(_root, "report.zip"), InvocationCoalescer.ArchiveNameFor([report], ".zip"));
        File("report.zip");
        Assert.Equal(Path.Combine(_root, "report (2).zip"), InvocationCoalescer.ArchiveNameFor([report], ".zip"));
    }

    [Fact]
    public void TheNameIsMadeUniqueOnlyInTheFolderItGoesTo()
    {
        string report = File("src", "report.txt");
        File("src", "report.osa"); // taken next to the source, not in the output folder
        string output = Path.Combine(_root, "out");
        Directory.CreateDirectory(output);
        Assert.Equal(Path.Combine(output, "report.osa"), InvocationCoalescer.ArchiveNameFor([report], ".osa", output));
    }

    [Fact]
    public void ADotFileKeepsItsWholeNameAndAFolderOfThatNameCounts()
    {
        string dot = File(".gitignore");
        Assert.Equal(Path.Combine(_root, ".gitignore.osa"), InvocationCoalescer.ArchiveNameFor([dot]));
        Directory.CreateDirectory(Path.Combine(_root, "photos.osa"));
        string folder = Path.Combine(_root, "photos");
        Directory.CreateDirectory(folder);
        Assert.Equal(Path.Combine(_root, "photos (2).osa"), InvocationCoalescer.ArchiveNameFor([folder]));
    }

    [Fact]
    public void SeveralItemsInOneFolderTakeItsNameAndOtherwiseADatedOne()
    {
        string a = File("set", "a.txt"), b = File("set", "b.txt"), c = File("other", "c.txt");
        Assert.Equal(Path.Combine(_root, "set", "set.osa"), InvocationCoalescer.ArchiveNameFor([a, b]));
        Assert.StartsWith("Archive ", Path.GetFileName(InvocationCoalescer.ArchiveNameFor([a, c])), StringComparison.Ordinal);
        Assert.Equal(2, InvocationCoalescer.ParentsOf([a, c]).Count);
    }

    [Fact]
    public void ADriveRootIsCalledArchive()
    {
        string root = Path.GetPathRoot(_root)!;
        Assert.Equal("Archive.osa", Path.GetFileName(InvocationCoalescer.ArchiveNameFor([root], ".osa", _root)));
    }

    // ------------------------------------------------------------------ the Compress page's preview

    private static FileAnalysis Analyse(string text)
    {
        string p = Path.Combine(Path.GetTempPath(), "osm-preview-" + Guid.NewGuid().ToString("N") + ".txt");
        System.IO.File.WriteAllText(p, text);
        try { return Sniffer.Analyze(p, 16); }
        finally { System.IO.File.Delete(p); }
    }

    [Fact]
    public void ThePlanNeverNamesACodecTheSettingsForbid()
    {
        var a = Analyse(string.Concat(Enumerable.Repeat("plain text that compresses well ", 4000)));
        var s = new OsmiumSettings();
        foreach (var codec in new Action<OsmiumSettings>[] { x => x.Codecs.AllowLzma = false, x => x.Codecs.AllowPpmd = false })
        {
            codec(s);
            foreach (var profile in new[] { "fast", "balanced" })
            {
                string plan = CompressPreview.PlanText(s, profile, [], new RuleSet(), "a.txt", 128_000, a, null);
                Assert.StartsWith("auto", plan, StringComparison.Ordinal);
                if (!s.Codecs.AllowLzma) Assert.DoesNotContain("lzma", plan, StringComparison.Ordinal);
                if (!s.Codecs.AllowPpmd) Assert.DoesNotContain("ppmd", plan, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("fast")]
    [InlineData("balanced")]
    public async Task ThePreviewNamesWhatThePlannerChoosesForTheSamples(string profile)
    {
        string dir = Path.Combine(_root, "samples");
        Directory.CreateDirectory(dir);
        var files = Osmium.Desktop.Samples.SampleFiles.Write(dir);
        var s = new OsmiumSettings();
        var po = JobManager.BuildPlanOptions(s, new JobRequest { Profile = profile }, new RuleSet(), null);
        var plan = await new Planner(po).BuildAsync(Scanner.Scan([dir], ct: TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        var chosen = plan.Groups.Select(g => "auto: " + CompressPreview.Short(g.Spec!)).ToHashSet();
        var previews = files.Select(f => CompressPreview.PlanText(s, profile, [], new RuleSet(), Path.GetFileName(f), new FileInfo(f).Length, Sniffer.Analyze(f, 16), null)).ToHashSet();
        Assert.Equal(chosen.Order(), previews.Order());
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(64, 8)]
    [InlineData(0, -1)] // all logical processors, at most eight
    public void ThePreviewAnalysesAsManyFilesAtOnceAsTheJobsPlanner(int threads, int expected)
    {
        var s = new OsmiumSettings();
        s.Performance.Threads = threads;
        if (expected < 0) expected = Math.Clamp(Environment.ProcessorCount, 1, 8);
        Assert.Equal(expected, CompressPreview.AnalysisDegree(s));
        Assert.Equal(expected, Planner.AnalysisDegree(JobManager.BuildPlanOptions(s, new JobRequest(), new RuleSet(), null).Threads));
    }

    [Fact]
    public void ARuleOrAPatchShowsInThePlan()
    {
        var a = Analyse("some text");
        var rules = new RuleSet { Rules = [new Rule { Match = new RuleMatch { Globs = ["**/*.txt"] }, Actions = new RuleActions { Store = true } }] }.AtLayer(RuleSet.LayerGlobal);
        Assert.Equal("Stored (rule)", CompressPreview.PlanText(new OsmiumSettings(), "balanced", [], rules, "a.txt", 10, a, null));
        var exclude = CompressPreview.PatchRule("a.txt", isFolder: false, "exclude");
        Assert.Equal("Left out by a rule", CompressPreview.PlanText(new OsmiumSettings(), "balanced", [exclude], new RuleSet(), "a.txt", 10, a, null));
        Assert.Equal("Patched: store", CompressPreview.PlanText(new OsmiumSettings(), "balanced", [], new RuleSet(), "a.txt", 10, a, "store"));
        Assert.Equal("auto", CompressPreview.PlanText(new OsmiumSettings(), "balanced", [], new RuleSet(), "a.txt", 10, null, null));
    }

    [Fact]
    public void PatchesAreKeyedToTheArchivePathOfEachInput()
    {
        Assert.Equal(["readme.txt", "readme.txt (2)", "docs"], CompressPreview.RootNames([Path.Combine(_root, "a", "readme.txt"), Path.Combine(_root, "b", "readme.txt"), Path.Combine(_root, "docs")]));
        var second = CompressPreview.PatchRule("readme.txt (2)", isFolder: false, "exclude");
        Assert.True(second.Matches("readme.txt (2)", 1, null));
        Assert.False(second.Matches("readme.txt", 1, null));
        var folder = CompressPreview.PatchRule("docs", isFolder: true, "store");
        Assert.True(folder.Matches("docs/deep/x.bin", 1, null));
        Assert.False(folder.Matches("docs2/x.bin", 1, null));
    }

    [Fact]
    public void AFilePatchLeavesASameNamedFileInsideAnotherInputAlone()
    {
        var a = Analyse("some text");
        Assert.Equal(["readme.txt", "docs"], CompressPreview.RootNames([Path.Combine(_root, "readme.txt"), Path.Combine(_root, "docs")]));
        var exclude = CompressPreview.PatchRule("readme.txt", isFolder: false, "exclude");
        Assert.Equal("Left out by a rule", CompressPreview.PlanText(new OsmiumSettings(), "balanced", [exclude], new RuleSet(), "readme.txt", 10, a, null));
        Assert.NotEqual("Left out by a rule", CompressPreview.PlanText(new OsmiumSettings(), "balanced", [exclude], new RuleSet(), "docs/readme.txt", 10, a, null));
    }

    [Fact]
    public void AFolderPatchLeavesASameNamedFolderInsideAnotherInputAlone()
    {
        var a = Analyse("some text");
        var exclude = CompressPreview.PatchRule("docs", isFolder: true, "exclude");
        Assert.Equal("Left out by a rule", CompressPreview.PlanText(new OsmiumSettings(), "balanced", [exclude], new RuleSet(), "docs/x", 10, a, null));
        Assert.NotEqual("Left out by a rule", CompressPreview.PlanText(new OsmiumSettings(), "balanced", [exclude], new RuleSet(), "other/docs/x", 10, a, null));
    }

    [Fact]
    public void PatchesOnAListOfInputsHoldToEachInputsArchivePath()
    {
        string readme = File("readme.txt");
        File("docs", "readme.txt");
        string docs = Path.Combine(_root, "docs");
        string second = File("b", "readme.txt");
        File("other", "docs", "x");
        string other = Path.Combine(_root, "other");
        var patches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [readme] = "exclude", [second] = "store", [docs] = "exclude",
        };
        var rules = CompressPreview.PatchRules([readme, docs, second, other], patches);
        Assert.Equal(3, rules.Count);
        var ruleSet = new RuleSet { Rules = rules };
        bool LeftOut(string rel) => ruleSet.Resolve(rel, 1, null, MethodRegistry.Default).Exclude;
        Assert.True(LeftOut("readme.txt"));
        Assert.True(LeftOut("docs/readme.txt"));
        Assert.False(LeftOut("readme.txt (2)"));
        Assert.False(LeftOut("other/docs/x"));
        Assert.False(LeftOut("other/readme.txt"));
        Assert.True(rules[2].Matches("readme.txt (2)", 1, null));
        Assert.False(rules[2].Matches("other/readme.txt (2)", 1, null));
    }

    [Theory]
    [InlineData("photo.jpg", "ZIP: stored")]
    [InlineData("notes.TXT", "ZIP: Deflate")]
    [InlineData("movie.MKV", "ZIP: stored")]
    public void TheZipPlanSaysWhatTheWriterDoes(string name, string expected) =>
        Assert.Equal(expected, CompressPreview.ZipPlanText(name, new HashSet<string> { "jpg", "mkv" }));
}
