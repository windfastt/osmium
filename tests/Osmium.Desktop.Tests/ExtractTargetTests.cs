using Osmium.Desktop.Jobs;

namespace Osmium.Desktop.Tests;

/// <summary>Where Extract here puts what it wrote: the pure decision.</summary>
public class ExtractTargetTests
{
    private static readonly string Dest = Path.Combine(Path.GetTempPath(), "osm-target", "Downloads");
    private static readonly string Archive = Path.Combine(Dest, "photos.zip");

    private static Func<string, bool> Taken(params string[] names)
    {
        var set = names.Select(n => Path.GetFullPath(Path.Combine(Dest, n))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return p => set.Contains(Path.GetFullPath(p));
    }

    [Fact]
    public void OneTopLevelFileMovesUp()
    {
        var d = ExtractTarget.Decide([("report.pdf", false)], Dest, Archive, Taken());
        Assert.Equal(ExtractTargetKind.MoveUp, d.Kind);
        Assert.Equal(Path.Combine(Dest, "report.pdf"), d.Target);
        Assert.False(d.Renamed);
    }

    [Fact]
    public void OneTopLevelFolderMovesUp()
    {
        var d = ExtractTarget.Decide([("photos", true)], Dest, Archive, Taken());
        Assert.Equal(ExtractTargetKind.MoveUp, d.Kind);
        Assert.Equal("photos", d.Item);
        Assert.Equal(Path.Combine(Dest, "photos"), d.Target);
    }

    [Fact]
    public void ManyItemsGoIntoAFolderNamedAfterTheArchive()
    {
        var d = ExtractTarget.Decide([("a.jpg", false), ("b.jpg", false), ("raw", true)], Dest, Archive, Taken());
        Assert.Equal(ExtractTargetKind.RenameFolder, d.Kind);
        Assert.Equal(Path.Combine(Dest, "photos"), d.Target);
    }

    [Fact]
    public void AnEmptyArchiveGetsItsFolderToo()
    {
        var d = ExtractTarget.Decide([], Dest, Path.Combine(Dest, "backup.tar.gz"), Taken());
        Assert.Equal(ExtractTargetKind.RenameFolder, d.Kind);
        Assert.Equal(Path.Combine(Dest, "backup"), d.Target);
    }

    [Theory]
    [InlineData("report.pdf", false, "report (2).pdf")]
    [InlineData("photos", true, "photos (2)")]
    [InlineData(".gitignore", false, ".gitignore (2)")]
    public void AClashWithAnExistingItemGetsAFreeName(string name, bool folder, string expected)
    {
        var d = ExtractTarget.Decide([(name, folder)], Dest, Archive, Taken(name));
        Assert.Equal(Path.Combine(Dest, expected), d.Target);
        Assert.True(d.Renamed);
    }

    [Fact]
    public void ManyItemsNeverMergeIntoAnExistingFolder()
    {
        var d = ExtractTarget.Decide([("a", false), ("b", false)], Dest, Archive, Taken("photos", "photos (2)"));
        Assert.Equal(Path.Combine(Dest, "photos (3)"), d.Target);
        Assert.True(d.Renamed);
    }

    [Fact]
    public void AnArchiveNamedOnlyWithDotsGetsASafeFolderName()
    {
        var d = ExtractTarget.Decide([("a", false), ("b", false)], Dest, Path.Combine(Dest, "...osa"), Taken());
        Assert.Equal(Dest, Path.GetDirectoryName(d.Target));
        Assert.NotEqual("..", Path.GetFileName(d.Target));
        Assert.NotEqual(".", Path.GetFileName(d.Target));
    }

    [Theory]
    [InlineData(".osmium-extract-0a1b2c", true)]
    [InlineData(".osmium-extract-0A1B2C", true)]
    [InlineData(".osmium-extract-0a1b2", false)]
    [InlineData(".osmium-extract-0a1b2cd", false)]
    [InlineData(".osmium-extract-zzzzzz", false)]
    [InlineData("osmium-extract-0a1b2c", false)]
    public void StagingNamesAreExact(string name, bool ok) => Assert.Equal(ok, ExtractTarget.IsStagingName(name));

    [Fact]
    public void NewStagingNamesPassTheCheck()
    {
        for (int i = 0; i < 20; i++) Assert.True(ExtractTarget.IsStagingName(ExtractTarget.NewStagingName()));
    }
}
