using Osmium.Core.Pipeline;
using Osmium.Core.Planning;

namespace Osmium.Core.Tests;

/// <summary>Parameter values and rules read the same under every regional setting, and say what is wrong.</summary>
public class ParamParsingTests
{
    [Theory]
    [InlineData("64M", 64L << 20)]
    [InlineData("64MiB", 64L << 20)]
    [InlineData("64mb", 64L << 20)]
    [InlineData("1.5k", 1536)]
    [InlineData("on", 1)]
    public void SizesAndSwitchesParseUnderEveryRegionalSetting(string text, long expected)
    {
        foreach (var culture in Cultures.Hard)
            Cultures.Under(culture, () => Assert.Equal(expected, ParamValues.ParseNumber(text)));
    }

    /// <summary>Spellings that rule files written for earlier versions hold.</summary>
    [Theory]
    [InlineData("64 MB", 64L << 20)]
    [InlineData(" 64M", 64L << 20)]
    [InlineData("64M ", 64L << 20)]
    [InlineData("64 G", 64L << 30)]
    [InlineData("1.5 G", 3L << 29)]
    [InlineData("+16", 16)]
    [InlineData("+.5k", 512)]
    [InlineData("-.5k", -512)]
    [InlineData(" on ", 1)]
    public void SpacesAndALeadingPlusAreAccepted(string text, long expected) => Assert.Equal(expected, ParamValues.ParseNumber(text));

    [Theory]
    [InlineData("99999999999G")]
    [InlineData("9223372036854775808")]
    [InlineData("99999999999999999999.5")]
    public void AValueOutOfRangeSaysSo(string text)
    {
        var e = Assert.ThrowsAny<FormatException>(() => ParamValues.ParseNumber(text));
        Assert.Contains("value out of range", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NaN.")]
    [InlineData("Infinity.")]
    [InlineData("-Infinity.")]
    [InlineData("k")]
    [InlineData("MiB")]
    [InlineData("b")]
    [InlineData("1,000.5")]
    [InlineData("+")]
    [InlineData("+-1")]
    [InlineData("6 4")]
    public void NotANumberIsRefused(string text) => Assert.ThrowsAny<FormatException>(() => ParamValues.ParseNumber(text));

    [Fact]
    public void ARepeatedParameterNameIsRefused()
    {
        var e = Assert.ThrowsAny<FormatException>(() => ParamValues.Parse("dict=16M, Dict=32M"));
        Assert.Contains("dict", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARuleRegexHasNoTimeToFailOnABusyMachine()
    {
        // Its first match builds the matcher's states (about 13 ms on an idle machine), and a time limit counts the
        // wall clock: under load the match threw instead of answering. The engine is linear in the path's length.
        var rule = new Rule { Id = "r", Match = new RuleMatch { Regex = "file" }, Actions = new RuleActions() };
        Assert.True(rule.Matches("in/file.txt", 1, null));
        var regex = (System.Text.RegularExpressions.Regex)typeof(Rule)
            .GetField("_regex", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(rule)!;
        Assert.Equal(System.Text.RegularExpressions.Regex.InfiniteMatchTimeout, regex.MatchTimeout);
    }

    [Fact]
    public void ARuleRegexIgnoresCaseTheSameUnderTurkish()
    {
        var rule = new Rule { Id = "r", Match = new RuleMatch { Regex = "file" }, Actions = new RuleActions() };
        Cultures.Under("tr-TR", () => Assert.True(rule.Matches("in/FILE.TXT", 1, null)));
    }
}
