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
}
