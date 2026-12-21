using Osmium.Core.Archives;
using Osmium.Desktop.Jobs;

namespace Osmium.Desktop.Tests;

/// <summary>What a ZIP job shows for each progress report: writing, then checking the written ZIP.</summary>
public class ZipProgressViewTests
{
    [Fact]
    public void WritingShowsItsBytesAndFiles()
    {
        var v = JobManager.ZipStatus(new ZipProgress(500, 1000, 1, 3, "in/a.txt", ZipPhase.Writing));
        Assert.Equal(("Writing", (long?)1000, (long?)500, "1/3 files"), (v.Phase, v.Total, v.In, v.Detail));
        Assert.Equal(0.5 * JobManager.ZipWritingShare, v.Fraction, 6);
    }

    [Fact]
    public void VerifyingIsAPhaseOfItsOwnThatCarriesTheFractionOnToTheEnd()
    {
        var start = JobManager.ZipStatus(new ZipProgress(0, 1000, 3, 3, null, ZipPhase.Verifying));
        var half = JobManager.ZipStatus(new ZipProgress(500, 1000, 3, 3, null, ZipPhase.Verifying));
        var end = JobManager.ZipStatus(new ZipProgress(1000, 1000, 3, 3, null, ZipPhase.Verifying));
        Assert.Equal("Verifying", half.Phase);
        Assert.Equal(JobManager.ZipWritingShare, start.Fraction, 6);
        Assert.True(half.Fraction > start.Fraction && half.Fraction < end.Fraction);
        Assert.Equal(1.0, end.Fraction, 6);
        // The bytes read from the sources stay as they were: checking reads the ZIP, not the files.
        Assert.Null(half.In);
        Assert.Null(half.Total);
        Assert.Equal("checking 3 files", half.Detail);
    }

    [Fact]
    public void AZipOfEmptyFilesStillMovesFromWritingToVerifying()
    {
        Assert.Equal(0, JobManager.ZipStatus(new ZipProgress(0, 0, 0, 2, "in/a", ZipPhase.Writing)).Fraction);
        Assert.Equal(JobManager.ZipWritingShare, JobManager.ZipStatus(new ZipProgress(0, 0, 2, 2, null, ZipPhase.Verifying)).Fraction, 6);
    }
}
