using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using static Osmium.Core.Tests.PlannerFixtures;

namespace Osmium.Core.Tests;

/// <summary>Excludes and rules match what the user wrote: paths below the chosen folder, written either way.</summary>
public class RuleMatchTests
{
    private static readonly MethodRegistry Reg = MethodRegistry.Default;

    [Fact]
    public void ExcludesWithAFolderMatchBelowTheChosenFolder()
    {
        using var t = new TempDir();
        string root = t.Sub("myproj");
        foreach (var parts in new[] { new[] { "node_modules", "pkg", "a.js" }, ["build", "out.o"], [".env"], ["src", ".env"], ["src", "a.c"] })
        {
            string path = Path.Combine([root, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }

        var scan = Scanner.Scan([root], new ScanOptions { Excludes = ["node_modules/**", "build/**", "/.env"] }, Ct);

        Assert.Equal(["myproj/src/.env", "myproj/src/a.c"], scan.Files.Select(f => f.RelPath));
    }

    [Theory]
    [InlineData("**/*.txt", "in/a\nb/x.txt", true)]
    [InlineData("*.txt", "in/x.txt\n", false)]
    [InlineData("*.txt", "in/x.txt", true)]
    [InlineData("docs/*.md", "in/docs/a.md", true)]
    [InlineData("docs/*.md", "in/sub/docs/a.md", false)]
    [InlineData("/a.md", "in/a.md", true)]
    [InlineData("/a.md", "in/sub/a.md", false)]
    public void GlobsCrossAnyCharacterOnlyWhereTheySay(string glob, string path, bool matches) =>
        Assert.Equal(matches, Glob.IsMatch(Glob.ToRegex(glob), path));

    private static Rule Rule(string id, string glob, string? pipeline = null, Dictionary<string, string>? param = null) =>
        new() { Id = id, Match = new RuleMatch { Globs = [glob] }, Actions = new RuleActions { Pipeline = pipeline, Params = param } };

    [Fact]
    public void AHigherRulesPipelineKeepsTheValuesItWritesOut()
    {
        var global = new RuleSet { Rules = [Rule("logs", "**/*.log", param: new() { ["ppmd.order"] = "16", ["ppmd.mem"] = "16M" })] }.AtLayer(RuleSet.LayerGlobal);
        var job = new RuleSet { Rules = [Rule("job", "*.log", pipeline: "ppmd(order=6)")] }.AtLayer(RuleSet.LayerJob);

        var eff = RuleSet.Combine(global, job).Resolve("in/a.log", 100, null, Reg);

        Assert.Equal(6, eff.Forced().Codec.Params.Get("order", 0));
        var later = RuleSet.Combine(job, new RuleSet { Rules = [Rule("late", "*.log", param: new() { ["ppmd.order"] = "4" })] }.AtLayer(RuleSet.LayerJob + 1))
            .Resolve("in/a.log", 100, null, Reg);
        Assert.Equal(4, later.Forced().Codec.Params.Get("order", 0));
    }

    [Fact]
    public void TheSearchLeavesRuleParametersAndAppliesRulesToAnAddedFilter()
    {
        var rules = new RuleSet { Rules = [Rule("r", "*", param: new() { ["lzma.lc"] = "0", ["x86.calls"] = "0" })] }.Resolve("in/a.exe", 100, null, Reg);
        var g = new PlanGroup { Key = "g", Class = Osmium.Core.Analysis.CompatClass.CodeX86, Rules = rules };
        var start = rules.Apply(PipelineSpec.Parse("lzma(lc=3,lp=0,pb=2)", Reg));

        var neighbours = new Planner(Options(Profile.Ultra, null)).Neighbours(g, start).ToList();

        Assert.All(neighbours, n => Assert.Equal(0, n.Codec.Params.Get("lc", -1)));
        var added = Assert.Single(neighbours, n => n.Filters.Any());
        Assert.Equal(0, added.Filters.Single().Params.Get("calls", 1));
    }

    [Theory]
    [InlineData(DedupMode.Files)]
    [InlineData(DedupMode.Chunks)]
    public async Task IdenticalFilesUnderDifferentRulesAreStoredEachByItsOwnRules(DedupMode dedup)
    {
        using var t = new TempDir();
        string dir = t.Sub("in");
        Directory.CreateDirectory(dir);
        var data = Synthetic.Text(200_000, seed: 2);
        File.WriteAllBytes(Path.Combine(dir, "a.txt"), data);
        File.WriteAllBytes(Path.Combine(dir, "b.txt"), data);
        var own = new Rule
        {
            Id = "fast-to-open", Match = new RuleMatch { Globs = ["b.txt"] },
            Actions = new RuleActions { ForbidCodecs = ["cm", "cm2", "lzma", "ppmd", "brotli", "bzip2", "deflate"], Solid = "own" },
        };
        var options = Options(Profile.Balanced, null) with { Dedup = dedup, Rules = RuleSet.Combine(RuleSet.BuiltIn(), new RuleSet { Rules = [own] }) };

        var plan = await new Planner(options).BuildAsync(Scanner.Scan([dir], ct: Ct), Ct);

        var b = plan.Files.Single(f => f.Src.RelPath == "in/b.txt");
        Assert.Equal(-1, b.DuplicateOf);
        Assert.All(b.Units, u => Assert.Equal(1, plan.Units[u].File));
        var group = Assert.Single(plan.Groups, g => g.Units.Intersect(b.Units).Any());
        Assert.Contains(group.Spec!.Codec.Method.Name, new[] { "zstd", "store" });
        Assert.Equal(b.Units.Order(), group.Units.Order());
    }

    [Theory]
    [InlineData("lzma(dict=1M)", "lzma", 2048L << 20)]
    [InlineData("ppmd(order=6,mem=1G)", null, 256L << 20)]
    [InlineData(null, "zstd,lzma,ppmd,cm,cm2,brotli,bzip2,deflate", 2048L << 20)]
    public async Task AForcedPipelineKeepsToTheRulesAndTheBudget(string? forced, string? forbid, long budget)
    {
        using var t = new TempDir();
        string dir = t.Sub("in");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "a.txt"), Synthetic.Text(100_000, seed: 3));
        var rules = forbid is null ? RuleSet.BuiltIn()
            : RuleSet.Combine(RuleSet.BuiltIn(), new RuleSet { Rules = [new Rule { Id = "f", Match = new RuleMatch { Globs = ["*"] }, Actions = new RuleActions { ForbidCodecs = forbid.Split(',') } }] });
        var options = Options(Profile.Balanced, null, memory: budget) with { ForcedPipeline = forced, Rules = rules };

        var plan = await new Planner(options).BuildAsync(Scanner.Scan([dir], ct: Ct), Ct);

        var spec = Assert.Single(plan.Groups).Spec!;
        if (forced is null) Assert.True(spec.IsStore, spec.ToString());
        else Assert.NotEqual(PipelineSpec.Parse(forced, Reg).ToString(), spec.ToString());
    }

    [Theory]
    [InlineData(@"\data\a.pak")]
    [InlineData("/data/a.pak")]
    [InlineData("data/a.pak")]
    [InlineData("game/data/a.pak")]
    public void ARulePathMatchesHoweverItIsWritten(string path)
    {
        var rules = new RuleSet { Rules = [new Rule { Id = "p", Match = new RuleMatch { Path = path }, Actions = new RuleActions { Store = true } }] };
        Assert.True(rules.Resolve("game/data/a.pak", 10, null, Reg).Pipeline?.IsStore);
        Assert.Null(rules.Resolve("game/other/a.pak", 10, null, Reg).Pipeline);
    }

    [Fact]
    public void ARootedRuleNamesTheWholeArchivePathOnly()
    {
        var file = new Rule { Match = new RuleMatch { Path = "readme.txt", Rooted = true } };
        Assert.True(file.Matches("readme.txt", 1, null));
        Assert.False(file.Matches("docs/readme.txt", 1, null));
        var folder = new Rule { Match = new RuleMatch { Globs = ["docs/**"], Rooted = true } };
        Assert.True(folder.Matches("docs/deep/x.bin", 1, null));
        Assert.False(folder.Matches("other/docs/x", 1, null));

        // Unset, a rule keeps matching below the first name, and rules.json written without it stays as it was.
        Assert.True(new Rule { Match = new RuleMatch { Path = "readme.txt" } }.Matches("docs/readme.txt", 1, null));
        Assert.True(new Rule { Match = new RuleMatch { Globs = ["docs/**"] } }.Matches("other/docs/x", 1, null));
        Assert.DoesNotContain("rooted", new RuleSet { Rules = [new Rule { Match = new RuleMatch { Path = "a" } }] }.ToJson());
        var parsed = RuleSet.Parse("""{ "rules": [ { "match": { "path": "readme.txt", "rooted": true } } ] }""");
        Assert.False(parsed.Rules[0].Matches("docs/readme.txt", 1, null));
    }
}
