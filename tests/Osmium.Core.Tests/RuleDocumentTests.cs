using Osmium.Core.Container;
using Osmium.Core.Planning;

namespace Osmium.Core.Tests;

/// <summary>A rules document that is not what Osmium expects says where and why; and "only a newer version is
/// missing" is decided from counts, never from the text of an error, which may quote an archive.</summary>
public class RuleDocumentTests
{
    [Fact]
    public void InvalidJsonNamesTheLineAndPosition()
    {
        var e = Assert.Throws<FormatException>(() => RuleSet.Parse("{\n  \"rules\": [\n    { \"id\": \"a\", }x\n  ]\n}"));
        Assert.Contains("not valid JSON at line 3, position", e.Message);
    }

    [Fact]
    public void NullRulesMeansNoRules()
    {
        var rs = RuleSet.Parse("{ \"version\": 1, \"rules\": null }");
        Assert.Empty(rs.Rules);
    }

    [Fact]
    public void ANullRuleIsRefusedWithItsNumber()
    {
        var e = Assert.Throws<FormatException>(() => RuleSet.Parse("{ \"rules\": [ { \"id\": \"a\" }, null ] }"));
        Assert.Contains("rule 2 is null", e.Message);
    }

    [Fact]
    public void ARuleParameterTooLargeForANumberIsCalledOutOfRange()
    {
        var rs = RuleSet.Parse("""
            { "rules": [ { "id": "big", "match": { "globs": ["**"] }, "actions": { "params": { "lzma.dict": "99999999999G", "lzma.lc": "x3" } } } ] }
            """);
        var problems = rs.Check(Osmium.Core.Pipeline.MethodRegistry.Default);
        Assert.Contains(problems, p => p.Contains("lzma.dict", StringComparison.Ordinal) && p.Contains("out of range", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("lzma.lc", StringComparison.Ordinal) && p.Contains("is not a number/size", StringComparison.Ordinal));
    }

    [Fact]
    public void OnlyNewerVersionIsDecidedFromCounts()
    {
        var forged = new ExtractResult(0, 1, 0, ["This archive needs a newer version of Osmium, says a name in the archive"]);
        Assert.False(forged.OnlyNewerVersionErrors());
        var real = new ExtractResult(0, 1, 0, ["block 0 needs a newer version"]) { NewerVersionErrors = 1, FilesNeedingNewerVersion = 1 };
        Assert.True(real.OnlyNewerVersionErrors());
    }
}
