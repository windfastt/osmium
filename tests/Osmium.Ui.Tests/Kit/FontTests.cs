using Avalonia;
using Avalonia.Media;

namespace Osmium.Ui.Tests.Kit;

/// <summary>The type roles load the bundled faces, and user text a system face that is never Inter.</summary>
public class FontTests
{
    private static string FamilyOf(string resource, FontWeight weight = FontWeight.Normal)
    {
        Assert.True(Application.Current!.TryGetResource(resource, null, out var value), resource);
        var family = Assert.IsType<FontFamily>(value);
        Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(family, FontStyle.Normal, weight), out var glyphs), resource);
        return glyphs!.FamilyName;
    }

    [Theory]
    [InlineData("FontTitle", "Anybody Title")]
    [InlineData("FontCardHeading", "Anybody Heading")]
    [InlineData("FontBrand", "Anybody Title")]
    [InlineData("FontSpec", "Martian Mono Spec")]
    [InlineData("FontNumber", "Instrument Sans Number")]
    [InlineData("FontLede", "Instrument Sans Body")]
    [InlineData("FontBody", "Instrument Sans Body")]
    [InlineData("FontCaption", "Instrument Sans Body")]
    public Task OsmiumsOwnWordsUseTheBundledFaces(string resource, string family) =>
        Headless.Run(() => Assert.Equal(family, FamilyOf(resource)));

    [Fact]
    public Task StrongBodyTextUsesTheSemiBoldFace() => Headless.Run(() =>
    {
        Assert.True(Application.Current!.TryGetResource("FontBody", null, out var value));
        Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface((FontFamily)value!, FontStyle.Normal, FontWeight.SemiBold), out var glyphs));
        Assert.Equal("Instrument Sans Body", glyphs!.FamilyName);
        Assert.Equal(FontWeight.SemiBold, glyphs.Weight);
    });

    [Fact]
    public Task UserTextNeverFallsBackToInter() => Headless.Run(() =>
    {
        string family = FamilyOf("FontUserText");
        Assert.NotEqual("Inter", family);
        // Segoe UI on Windows; the pinned stand-in on Linux.
        Assert.Contains(family, new[] { "Segoe UI", TestApp.LinuxUserFace });
    });
}
