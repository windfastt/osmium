using Osmium.Desktop.Archives;

namespace Osmium.Desktop.Tests.Archives;

/// <summary>Where an archive extracts by default.</summary>
public sealed class ExtractDestinationTests : IDisposable
{
    private readonly string _root = TestFolder.Create("osm-dest-");

    public ExtractDestinationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        TestFolder.Delete(_root);
    }

    [Theory]
    [InlineData("photos.osa", "photos")]
    [InlineData("photos.zip", "photos")]
    [InlineData("photos.tar.gz", "photos")]
    [InlineData("photos.tgz", "photos")]
    [InlineData("my.holiday.2024.7z", "my.holiday.2024")]
    [InlineData("CON.zip", "_CON.zip files")]
    public void NamedAfterTheArchive(string file, string folder) =>
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, folder)), Path.GetFullPath(ExtractDestination.For(Path.Combine(_root, file))));

    [Fact]
    public void MadeUniqueNextToTheArchive()
    {
        Directory.CreateDirectory(Path.Combine(_root, "a"));
        File.WriteAllText(Path.Combine(_root, "a (2)"), "x");
        Assert.Equal(Path.Combine(_root, "a (3)"), ExtractDestination.For(Path.Combine(_root, "a.osa")));
        Assert.Equal(Path.Combine(_root, "a (recovered)"), ExtractDestination.For(Path.Combine(_root, "a.osa"), " (recovered)"));
    }
}

/// <summary>Which files Osmium asks about before opening them.</summary>
public sealed class OpenSafetyTests
{
    [Fact]
    public void EveryListedExtensionNeedsTheWarning()
    {
        string[] listed = [".exe", ".com", ".scr", ".pif", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".hta", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle", ".msp", ".lnk", ".url", ".reg",
            ".jar", ".cpl", ".chm", ".msc", ".scf", ".library-ms", ".searchconnector-ms", ".settingcontent-ms", ".appref-ms",
            ".application", ".rdp", ".diagcab", ".iso", ".img", ".vhd", ".vhdx", ".xll", ".inf", ".gadget"];
        foreach (var ext in listed) Assert.True(OpenSafety.NeedsWarning("x" + ext), ext);
        Assert.Equal(listed.Length, OpenSafety.Extensions.Count);
    }

    [Theory]
    [InlineData("setup.exe", true)]
    [InlineData("SETUP.EXE", true)]
    [InlineData("setup.exe.", true)]
    [InlineData("setup.exe . .", true)]
    [InlineData("invoice.pdf.exe", true)]
    [InlineData("a.pdf .cmd", true)]
    [InlineData("report.txt", false)]
    [InlineData("photo.png", false)]
    [InlineData("exe", false)]
    [InlineData("setup.exe.txt", false)]
    [InlineData("docs/run.bat", true)]
    public void DecidedOnTheFinalExtension(string name, bool warn) => Assert.Equal(warn, OpenSafety.NeedsWarning(name));
}

/// <summary>Which selections may be dragged or copied.</summary>
public sealed class DragLimitsTests
{
    [Fact]
    public void SmallSelectionsPass() => Assert.Null(DragLimits.Check(new SelectionSummary(3, 2_000_000, 0, 3)));

    [Fact]
    public void MoreThanAThousandFilesIsRefused() => Assert.Equal(DragLimits.TooLarge, DragLimits.Check(new SelectionSummary(1001, 10, 0, 1)));

    [Fact]
    public void MoreThan256MiBIsRefused()
    {
        Assert.Null(DragLimits.Check(new SelectionSummary(1, 256L << 20, 0, 1)));
        Assert.Equal(DragLimits.TooLarge, DragLimits.Check(new SelectionSummary(1, (256L << 20) + 1, 0, 1)));
    }

    [Fact]
    public void UnknownSizesCountAsTooLarge() => Assert.Equal(DragLimits.TooLarge, DragLimits.Check(new SelectionSummary(1, null, 0, 1)));

    [Fact]
    public void AnEmptySelectionHasNothingToDrag() => Assert.NotNull(DragLimits.Check(new SelectionSummary(0, 0, 1, 1)));
}

/// <summary>Whole-path containment.</summary>
public sealed class PathContainmentTests : IDisposable
{
    private readonly string _root = TestFolder.Create("osm-contain-");

    public PathContainmentTests() => Directory.CreateDirectory(Path.Combine(_root, "tmp"));

    public void Dispose()
    {
        TestFolder.Delete(_root);
    }

    private string Tmp => Path.Combine(_root, "tmp");

    [Fact]
    public void TheFolderItselfIsInside() => Assert.True(PathContainment.IsInside(Tmp, Tmp));

    [Fact]
    public void AChildIsInside()
    {
        Assert.True(PathContainment.IsInside(Tmp, Path.Combine(Tmp, "a", "b.txt")));
        Assert.True(PathContainment.IsBelow(Tmp, Path.Combine(Tmp, "a")));
        Assert.False(PathContainment.IsBelow(Tmp, Tmp));
    }

    [Fact]
    public void ASiblingWithTheSamePrefixIsOutside()
    {
        Directory.CreateDirectory(Path.Combine(_root, "tmp-x"));
        Assert.False(PathContainment.IsInside(Tmp, Path.Combine(_root, "tmp-x")));
        Assert.False(PathContainment.IsInside(Tmp, Path.Combine(_root, "tmp-x", "f.txt")));
        Assert.False(PathContainment.IsInside(Tmp, Path.Combine(_root, "tmpx")));
    }

    [Fact]
    public void ByNameADriveRootContainsItsPathsAndAFolderNotItsPrefixTwin()
    {
        string root = Path.GetPathRoot(Path.GetFullPath(_root))!;
        string x = Path.Combine(root, "x");
        Assert.True(PathContainment.IsBelowByName(root, x));
        Assert.True(PathContainment.IsBelowByName(root, Path.Combine(x, "a.txt")));
        Assert.False(PathContainment.IsBelowByName(root, root));
        Assert.True(PathContainment.IsBelowByName(x, Path.Combine(x, "a.txt")));
        Assert.True(PathContainment.IsBelowByName(x + Path.DirectorySeparatorChar, Path.Combine(x, "a.txt")));
        Assert.False(PathContainment.IsBelowByName(x, x));
        Assert.False(PathContainment.IsBelowByName(x, Path.Combine(root, "x-y")));
        Assert.False(PathContainment.IsBelowByName(x, Path.Combine(root, "x-y", "a.txt")));
        Assert.False(PathContainment.IsBelowByName(x, Path.Combine(root, "X", "a.txt"), StringComparison.Ordinal));
        Assert.True(PathContainment.IsBelowByName(x, Path.Combine(root, "X", "a.txt")));
    }

    [Fact]
    public void DotDotSegmentsAreResolved()
    {
        Assert.False(PathContainment.IsInside(Tmp, Path.Combine(Tmp, "..", "other")));
        Assert.True(PathContainment.IsInside(Tmp, Path.Combine(Tmp, "a", "..", "b")));
    }

    [Fact]
    public void TrailingSeparatorsDoNotMatter()
    {
        Assert.True(PathContainment.IsInside(Tmp + Path.DirectorySeparatorChar, Path.Combine(Tmp, "a")));
        Assert.True(PathContainment.IsInside(Tmp, Tmp + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void CaseFollowsThePlatform()
    {
        string upper = Path.Combine(_root, "TMP", "a");
        Assert.Equal(OperatingSystem.IsWindows(), PathContainment.IsInside(Tmp, upper));
    }

    [Fact]
    public void ALinkInsideThatPointsOutsideIsOutside()
    {
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        string link = Path.Combine(Tmp, "link");
        try { Directory.CreateSymbolicLink(link, outside); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Making a symbolic link needs a privilege this account does not have.");
        }
        Assert.False(PathContainment.IsInside(Tmp, link));
        Assert.False(PathContainment.IsInside(Tmp, Path.Combine(link, "f.txt")));
    }

    [Fact]
    public void AShortNameSpellingOfAPathOutsideIsOutside()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("8.3 short names exist only on Windows.");
        string longName = Path.Combine(_root, "averyveryverylongfoldername");
        Directory.CreateDirectory(longName);
        string? shortName = ShortName(longName);
        if (shortName is null || shortName == longName) Assert.Skip("This volume does not make 8.3 short names.");
        Assert.False(PathContainment.IsInside(Tmp, shortName!));
        Assert.True(PathContainment.SamePath(longName, shortName!));
    }

    private static string? ShortName(string path)
    {
        var buffer = new char[1024];
        uint n = GetShortPathNameW(path, buffer, (uint)buffer.Length);
        return n == 0 ? null : new string(buffer, 0, (int)n);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string longPath, char[] shortPath, uint length);
}
