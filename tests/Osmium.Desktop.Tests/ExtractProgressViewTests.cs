using Osmium.Core.Container;
using Osmium.Desktop.Jobs;

namespace Osmium.Desktop.Tests;

/// <summary>What an extract or test job shows for each progress report.</summary>
public class ExtractProgressViewTests
{
    [Fact]
    public void ThePasswordCheckShowsAsItsOwnPhaseWithTheBytesChecked()
    {
        var v = JobManager.ExtractStatus(new ExtractProgress(0, 1000, 0, 3, null, CheckingPassword: true, CheckDone: 250, CheckTotal: 1000), test: false);
        Assert.Equal("Checking the password", v.Phase);
        Assert.Equal(0.25, v.Fraction);
        // The extraction's own totals are left as they are.
        Assert.Null(v.Total);
        Assert.Null(v.In);
        Assert.Null(v.Detail);
    }

    [Fact]
    public void APasswordCheckOfUnknownSizeShowsNoFraction() =>
        Assert.Equal(0, JobManager.ExtractStatus(new ExtractProgress(0, 0, 0, 0, null, CheckingPassword: true), test: true).Fraction);

    [Theory]
    [InlineData(false, "Extracting")]
    [InlineData(true, "Testing")]
    public void ExtractionShowsItsBytesAndFiles(bool test, string phase)
    {
        var v = JobManager.ExtractStatus(new ExtractProgress(500, 1000, 1, 3, "a.txt"), test);
        Assert.Equal((phase, 0.5, (long?)1000, (long?)500, "1/3 files"), (v.Phase, v.Fraction, v.Total, v.In, v.Detail));
        var unknown = JobManager.ExtractStatus(new ExtractProgress(700, 0, 2, 0, "a.txt"), test);
        Assert.Equal((phase, 0.0, (long?)0, (long?)700, "2 files so far"), (unknown.Phase, unknown.Fraction, unknown.Total, unknown.In, unknown.Detail));
    }
}
