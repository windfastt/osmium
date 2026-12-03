using System.Globalization;
using Osmium.Core.Container;

namespace Osmium.Core.Tests;

/// <summary>The salvage report is written as extraction writes a file: through a part file, never through a link.</summary>
public sealed class SalvageReportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An archive whose file list is cut off, so that salvage writes block files and a report.</summary>
    private static string WithoutIndex(TempDir t)
    {
        string path = SalvageLimitTests.Write(t.Sub("a.osa"), [("a.txt", "alpha"u8.ToArray()), ("b.txt", "beta"u8.ToArray())]);
        var b = File.ReadAllBytes(path);
        long indexOffset = BitConverter.ToInt64(b, b.Length - Osa.FooterSize);
        File.WriteAllBytes(t.Sub("cut.osa"), b[..(int)indexOffset]);
        return t.Sub("cut.osa");
    }

    [Fact]
    public void TheReportIsNeverWrittenThroughALinkThatPointsNowhere()
    {
        using var t = new TempDir();
        string archive = WithoutIndex(t);
        string dest = t.Sub("out");
        Directory.CreateDirectory(dest);
        string outside = t.Sub("outside.txt");
        string link = Path.Combine(dest, Salvage.ReportFileName);
        try { File.CreateSymbolicLink(link, outside); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Assert.Skip("Symbolic links cannot be created here (Windows needs Developer Mode or administrator rights)."); }

        foreach (var mode in new[] { OverwriteMode.Rename, OverwriteMode.Overwrite })
        {
            var res = Salvage.Run(archive, dest, null, new SalvageOptions { Overwrite = mode }, Ct);
            Assert.NotNull(res.ReportPath);
            Assert.NotEqual(Path.GetFullPath(link), Path.GetFullPath(res.ReportPath));
            Assert.Null(new FileInfo(res.ReportPath).LinkTarget);
            Assert.Contains("Salvaged by", File.ReadAllText(res.ReportPath));
            Assert.False(File.Exists(outside));
            Assert.Equal(Path.GetFullPath(outside), Path.GetFullPath(Path.Combine(dest, new FileInfo(link).LinkTarget!)));
            Assert.DoesNotContain(Directory.GetFiles(dest), f => f.Contains(".osmium-part", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void AnEarlierReportIsReplacedOnlyWhenAsked()
    {
        using var t = new TempDir();
        string archive = WithoutIndex(t);
        string dest = t.Sub("out");
        Directory.CreateDirectory(dest);
        string earlier = Path.Combine(dest, Salvage.ReportFileName);
        File.WriteAllText(earlier, "earlier");

        var res = Salvage.Run(archive, dest, null, new SalvageOptions { Overwrite = OverwriteMode.Rename }, Ct);
        Assert.Equal(Path.GetFullPath(Path.Combine(dest, "salvage-report (2).txt")), Path.GetFullPath(res.ReportPath!));
        Assert.Equal("earlier", File.ReadAllText(earlier));

        res = Salvage.Run(archive, dest, null, new SalvageOptions { Overwrite = OverwriteMode.Overwrite }, Ct);
        Assert.Equal(Path.GetFullPath(earlier), Path.GetFullPath(res.ReportPath!));
        Assert.Contains("Salvaged by", File.ReadAllText(earlier));
    }

    [Fact]
    public void TheReportsTimeIsTheSameInEveryCulture()
    {
        using var t = new TempDir();
        string archive = WithoutIndex(t);
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("th-TH"); // a Buddhist calendar: 2026 is 2569
            var res = Salvage.Run(archive, t.Sub("out"), null, null, Ct);
            string line = File.ReadLines(res.ReportPath!).Single(l => l.StartsWith("Salvaged by", StringComparison.Ordinal));
            Assert.Matches(@$", {DateTime.UtcNow.Year}-\d\d-\d\d \d\d:\d\d UTC$", line);
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }
}
