using System.Text.Json;
using Osmium.Desktop.Theming;

namespace Osmium.Desktop.Tests.Theming;

public class TypeScaleTests
{
    private static readonly HashSet<string> BundledFamilies = TypeScale.BundledFiles.Select(b => b.Family).ToHashSet();

    [Fact]
    public void EveryRoleHasOneSpecWithAFaceAndAFallback()
    {
        Assert.Equal(Enum.GetValues<TypeRole>().Order(), TypeScale.All.Select(s => s.Role).Order());
        Assert.All(TypeScale.All, s =>
        {
            Assert.False(string.IsNullOrWhiteSpace(s.Face));
            Assert.NotEmpty(s.Fallbacks);
            Assert.DoesNotContain(s.Face, s.Fallbacks);
            Assert.All(s.Fallbacks, f => Assert.DoesNotContain(f, BundledFamilies));
        });
    }

    [Fact]
    public void NoRoleUsesSegoeUiVariable() =>
        Assert.All(TypeScale.All, s => Assert.DoesNotContain(s.Fallbacks.Prepend(s.Face), f => f.Contains("Variable", StringComparison.Ordinal)));

    [Fact]
    public void TextIsAtLeastElevenDips()
    {
        Assert.All(TypeScale.All, s => Assert.True(s.Size >= 11f, $"{s.Role}: {s.Size} DIP"));
        Assert.True(TypeScale.Get(TypeRole.Title).Size > TypeScale.Get(TypeRole.CardHeading).Size);
        Assert.True(TypeScale.Get(TypeRole.CardHeading).Size > TypeScale.Get(TypeRole.Body).Size);
        Assert.True(TypeScale.Get(TypeRole.Lede).Size >= TypeScale.Get(TypeRole.Body).Size);
        Assert.Equal(TypeScale.Get(TypeRole.Body).Size, TypeScale.Get(TypeRole.UserText).Size);
    }

    [Fact]
    public void BundledFacesAreOnlyForOsmiumsOwnWords()
    {
        var bundled = TypeScale.All.Where(s => s.Bundled).Select(s => s.Role).ToHashSet();
        Assert.Subset(TypeScale.OwnWordsRoles.ToHashSet(), bundled);
        foreach (var role in TypeScale.UserDataRoles.Append(TypeRole.NumberLive))
            Assert.DoesNotContain(role, bundled);
        Assert.All(TypeScale.All, s => Assert.Equal(s.Bundled, BundledFamilies.Contains(s.Face)));
    }

    [Fact]
    public void SpecLinesAndTagsAreCapitals()
    {
        Assert.Equal("ARCHIVE · .OSA 1.1", TypeScale.Cased(TypeRole.Spec, "Archive · .osa 1.1"));
        Assert.Equal("Compress", TypeScale.Cased(TypeRole.Title, "Compress"));
        Assert.True(TypeScale.Get(TypeRole.Tag).Uppercase);
    }

    [Fact]
    public void BundledFacesMatchTheFontBuild()
    {
        string json = File.ReadAllText(Path.Combine(ColorTokenTests.RepositoryRoot(), "tools", "fonts", "fonts.json"));
        var instances = JsonDocument.Parse(json).RootElement.GetProperty("instances").EnumerateArray()
            .ToDictionary(i => i.GetProperty("file").GetString()!);
        Assert.Equal(TypeScale.BundledFiles.Select(b => b.File).Order(), instances.Keys.Order());
        foreach (var (file, family, weight) in TypeScale.BundledFiles)
        {
            Assert.Equal(family, instances[file].GetProperty("family").GetString());
            Assert.Equal(weight, instances[file].GetProperty("axes").GetProperty("wght").GetDouble());
        }
        Assert.All(TypeScale.All.Where(s => s.Bundled), s =>
        {
            var (file, _, _) = TypeScale.BundledFiles.Single(b => b.Family == s.Face && b.Weight == s.Weight);
            var axes = instances[file].GetProperty("axes");
            Assert.Equal(s.Weight, axes.GetProperty("wght").GetDouble());
            Assert.Equal(s.Width, axes.GetProperty("wdth").GetDouble());
        });
    }
}
