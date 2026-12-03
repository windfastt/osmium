using System.Globalization;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Tray;

namespace Osmium.Desktop.Tests;

/// <summary>What the Jobs page, the tray menu and the balloons say about how a job ended.</summary>
public class JobOutcomeTextTests
{
    private static JobSnapshot Job(JobKind kind, JobState state = JobState.Completed, int leftOut = 0, int unverified = 0, string name = "photos.zip") =>
        new(Guid.NewGuid(), name, kind, state, state == JobState.Completed ? "Done" : state.ToString(), 1, 1000, 400, 1000,
            TimeSpan.FromSeconds(3), null, null, state == JobState.Failed ? "Wrong password." : null, null, DateTime.UtcNow, [])
        { LeftOut = leftOut, Unverified = unverified };

    [Theory]
    [InlineData(JobKind.Extract, 1, "Completed — 1 item not extracted")]
    [InlineData(JobKind.Extract, 2500, "Completed — 2,500 items not extracted")]
    [InlineData(JobKind.Compress, 1, "Completed — 1 file left out")]
    [InlineData(JobKind.Compress, 3, "Completed — 3 files left out")]
    [InlineData(JobKind.Extract, 0, "Done")]
    public void FinishedStatusSaysWhatWasLeftOut(JobKind kind, int leftOut, string expected)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE"); // the words do not follow the culture
            Assert.Equal(expected, TrayText.FinishedStatus(Job(kind, leftOut: leftOut)));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void ATestWithUnverifiedFilesNeverSaysEveryFileVerified()
    {
        var one = Job(JobKind.Test, unverified: 1);
        Assert.Equal("Read completely — 1 file has no stored checksum", TrayText.FinishedStatus(one));
        var (title, body, error) = TrayText.Completion(one);
        Assert.Equal("Archive read", title);
        Assert.DoesNotContain("every file verified", body, StringComparison.Ordinal);
        Assert.False(error);
        Assert.Equal("Archive OK", TrayText.Completion(Job(JobKind.Test)).Title);
    }

    [Fact]
    public void ALeftOutResultGetsAWarningBalloonThatPointsToTheList()
    {
        var j = Job(JobKind.Extract, leftOut: 2);
        var (title, body, _) = TrayText.Completion(j);
        Assert.Equal("Extraction finished — 2 items not extracted", title);
        Assert.Contains("Open Osmium to see the list", body, StringComparison.Ordinal);
        Assert.Equal(NotifyKind.Warning, TrayText.CompletionKind(j));
        Assert.Equal("Compression finished — 1 file left out", TrayText.Completion(Job(JobKind.Compress, leftOut: 1)).Title);
        Assert.Equal(NotifyKind.Error, TrayText.CompletionKind(Job(JobKind.Extract, JobState.Failed)));
        Assert.Equal(NotifyKind.Info, TrayText.CompletionKind(Job(JobKind.Extract)));
    }

    [Fact]
    public void GroupedBalloonsCountByState()
    {
        Assert.Equal("3 jobs completed", TrayText.Aggregate([Job(JobKind.Extract), Job(JobKind.Extract), Job(JobKind.Test)]).Body);
        Assert.Equal("3 jobs canceled", TrayText.Aggregate([Job(JobKind.Extract, JobState.Canceled), Job(JobKind.Extract, JobState.Canceled), Job(JobKind.Test, JobState.Canceled)]).Body);
        Assert.Equal("2 completed, 1 failed, 1 canceled, 1 with items left out",
            TrayText.Aggregate([Job(JobKind.Extract, leftOut: 1), Job(JobKind.Test), Job(JobKind.Test, JobState.Failed), Job(JobKind.Test, JobState.Canceled)]).Body);
    }

    [Fact]
    public void TheTooltipKeepsTheQueueCountAndEscapesTheName()
    {
        var running = Job(JobKind.Extract, JobState.Running, name: new string('n', 140)) with { Fraction = 0.4 };
        var queued = Job(JobKind.Extract, JobState.Queued);
        string tip = TrayText.Tooltip([running, queued, queued]);
        Assert.EndsWith(" (+2 queued)", tip, StringComparison.Ordinal);
        Assert.True(tip.Length <= TrayText.TooltipMax);
        var spoofed = Job(JobKind.Extract, JobState.Running, name: "invoice‮fdp.exe.osa");
        Assert.DoesNotContain('‮', TrayText.Tooltip([spoofed]));
        Assert.DoesNotContain('⁦', TrayText.Completion(Job(JobKind.Extract, name: "a⁦b.osa")).Body);
    }

    [Fact]
    public void ABucketForANonNumberIsZero()
    {
        Assert.Equal(0, TrayText.Bucket(double.NaN));
        Assert.Equal(25, TrayText.Bucket(7));
    }
}
