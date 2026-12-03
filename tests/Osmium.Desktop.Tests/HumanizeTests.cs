using System.Globalization;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Text;

namespace Osmium.Desktop.Tests;

/// <summary>Identifiers shown as plain words, with the raw value kept for saving.</summary>
public class HumanizeTests
{
    [Theory]
    [InlineData("MinimizeToTray", "Minimize to tray")]
    [InlineData("NextToSource", "Next to source")]
    [InlineData("FailuresOnly", "Failures only")]
    [InlineData("BelowNormal", "Below normal")]
    [InlineData("UseAESKeys", "Use AES keys")]
    [InlineData("CPUBound", "CPU bound")]
    [InlineData("ToZIP", "To ZIP")]
    [InlineData("OpenURL", "Open URL")]
    [InlineData("JobID", "Job ID")]
    [InlineData("MaxRAM", "Max RAM")]
    [InlineData("SizeInGiB", "Size in GiB")]
    [InlineData("Lzma2Fast", "Lzma2 fast")]
    [InlineData("Lzma2", "Lzma2")]
    [InlineData("Win32", "Win32")]
    [InlineData("Balanced", "Balanced")]
    [InlineData("A", "A")]
    [InlineData("", "")]
    [InlineData("Already spaced Words", "Already spaced Words")]
    [InlineData("lzma", "lzma")]
    [InlineData("camelCase", "camelCase")]
    [InlineData("AES", "AES")]
    public void Words(string raw, string expected) => Assert.Equal(expected, Humanize.Words(raw));

    [Fact]
    public void TheWordsDoNotDependOnTheCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            Assert.Equal("Minimize to tray", Humanize.Words("MinimizeToTray"));
            Assert.Equal("Next to source", Humanize.Words("NextToSource"));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void AChoiceKeepsItsRawValue()
    {
        var (display, value) = Humanize.Choice("MinimizeToTray");
        Assert.Equal("Minimize to tray", display);
        Assert.Equal("MinimizeToTray", value);
    }

    [Fact]
    public void EveryEnumSettingShowsWordsThatMapBackToOneValue()
    {
        foreach (var d in SettingReflector.Describe(new OsmiumSettings()).Where(d => d.ValueType.IsEnum))
        {
            var shown = d.Choices!.Select(c => Humanize.Choice(c)).ToList();
            Assert.Equal(shown.Count, shown.Select(s => s.Display).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var (display, value) in shown)
            {
                Assert.Single(shown, s => s.Display == display);
                Assert.True(Enum.IsDefined(d.ValueType, Enum.Parse(d.ValueType, value)), $"{d.Key}: {value}");
            }
        }
    }
}
