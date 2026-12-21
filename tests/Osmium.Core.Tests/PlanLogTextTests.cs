using System.Text;
using System.Text.Json;
using Osmium.Core.Text;

namespace Osmium.Core.Tests;

public class PlanLogTextTests
{
    private static byte[] Json(IEnumerable<string> lines) => JsonSerializer.SerializeToUtf8Bytes(lines.ToArray());

    [Fact]
    public void ARealPlanLogIsShownWhole()
    {
        string[] lines =
        [
            "group 0: CodeX86, 11 unit(s), 66,486,784 bytes, e.g. ELF X64",
            "  pruned x86v2(calls=1)+cm2(apm=7,limit=255,lr=16,lr2=10,mem=22,minlen=6,models=12287,stride=0) (rules, memory or profile)",
            "  rung 65,536 B: " + string.Join(", ", Enumerable.Range(0, 12).Select(i => $"lzma(dict=32M,fb=273,lc={i % 4},lp=0,mf=1,pb=2) = {i:N0}")),
            "  chose x86v2(calls=1)+lzma(dict=32M,fb=273,lc=0,lp=2,mf=1,pb=2) (profile default)",
        ];
        Assert.Equal(lines, PlanLogText.Lines(Json(lines)));
    }

    [Fact]
    public void LinesAreEscaped() =>
        Assert.Equal(["group 0: a\\u001b[2J<U+202E>"], PlanLogText.Lines(Json(["group 0: a\u001b[2J\u202E"])));

    [Fact]
    public void AHugeLineIsCapped()
    {
        var shown = PlanLogText.Lines(Json(["\u200b" + new string('p', 100_000)]));
        string line = Assert.Single(shown);
        Assert.Equal(PlanLogText.LineMax, line.Length);
        Assert.StartsWith("<U+200B>ppp", line);
        Assert.EndsWith("p…", line);
    }

    [Fact]
    public void ManyLinesAreCappedWithANote()
    {
        var shown = PlanLogText.Lines(Json(Enumerable.Range(0, PlanLogText.LinesMax + 1234).Select(i => "line " + i)));
        Assert.Equal(PlanLogText.LinesMax + 1, shown.Count);
        Assert.Equal("line " + (PlanLogText.LinesMax - 1), shown[^2]);
        Assert.Equal("… 1,234 more lines", shown[^1]);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"a\":1}")]
    [InlineData("[\"one\", 2")]
    [InlineData("[\"one\", \"\\uD800\"]")]
    public void ALogThatCannotBeReadSaysSo(string json)
    {
        var shown = PlanLogText.Lines(Encoding.UTF8.GetBytes(json));
        Assert.Equal("(the rest of the plan log cannot be read)", shown[^1]);
        Assert.All(shown.SkipLast(1), l => Assert.Equal("one", l));
    }

    [Fact]
    public void NullAndEmptyLinesAreShownEmpty() =>
        Assert.Equal(["", "b"], PlanLogText.Lines(Encoding.UTF8.GetBytes("[null, \"b\"]")));
}
