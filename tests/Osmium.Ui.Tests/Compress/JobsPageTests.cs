using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Samples;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Pages;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Tests.Compress;

[Collection(nameof(CompressPageTests))]
public sealed class JobsPageTests : IDisposable
{
    private readonly string _root = TestFolder.Create("osm-jobs-page-");

    public JobsPageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        TestFolder.Delete(_root);
    }

    private static MainWindow Open(HostLink host, string theme)
    {
        var w = new MainWindow(host) { Width = 1040, Height = 760, RequestedThemeVariant = Render.Variant(theme) };
        Render.Show(w);
        w.Navigate(PageNames.Jobs);
        Dispatcher.UIThread.RunJobs();
        return w;
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("hc")]
    public Task FinishedJobsShowTheirOutcomeAndLog(string theme) => Headless.Run(async () =>
    {
        using var tray = new FakeTray();
        string samples = Path.Combine(_root, "samples");
        Directory.CreateDirectory(samples);
        SampleFiles.Write(samples);
        var id = await tray.Host.Jobs.EnqueueAsync(new JobRequest { Kind = JobKind.Compress, Inputs = [samples], Output = Path.Combine(_root, "samples.osa"), Profile = "balanced" });
        FakeTray.Until(() => tray.Host.Jobs.Snapshots.Any(j => j.Id == id && !j.IsActive));
        var w = Open(tray.Host, theme);
        var page = w.Page<JobsPage>(PageNames.Jobs);
        await page.SelectJob(id);
        Dispatcher.UIThread.RunJobs();
        Render.Shoot(w, "page-jobs");
        Assert.True(page.ResultCard.IsEffectivelyVisible);
        Assert.False(page.RunningCard.IsVisible);
        var texts = w.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("Done", texts);
        Assert.Contains("Original", texts);
        var state = Render.Automation(page).Select(a => a.Name).ToList();
        Assert.Contains("Completed", state);
        var log = w.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "Log");
        Assert.Equal(Avalonia.Media.TextWrapping.Wrap, log.TextWrapping);
        Assert.Contains("chose", log.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(w.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>(), b => b.IsEffectivelyVisible && b.Orientation == Avalonia.Layout.Orientation.Horizontal);
        w.Close();
    });

    [Fact]
    public Task ACompletedJobWithWarningsIsTaggedAsSuchAndNotAsDone() => Headless.Run(() =>
    {
        static JobSnapshot Done(int warnings) =>
            new(Guid.NewGuid(), "old.zip", JobKind.Extract, JobState.Completed, "Done", 1, 1000, 1000, 1000, TimeSpan.FromSeconds(1), null, null, null, null, DateTime.UtcNow, [])
            { Warnings = warnings };
        var warned = JobsPage.TagOf(Done(2));
        Assert.Equal("COMPLETED WITH WARNINGS", warned.Text);
        Assert.Equal(TagKind.Warning, warned.Kind);
        var plain = JobsPage.TagOf(Done(0));
        Assert.Equal("Done", plain.Text);
        Assert.Equal(TagKind.Success, plain.Kind);
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task NoJobsYetInvitesACompression(string theme) => Headless.Run(() =>
    {
        var w = Open(HostLink.Offline(), theme);
        Render.Shoot(w, "page-jobs-empty");
        var page = w.Page<JobsPage>(PageNames.Jobs);
        Assert.Equal("No jobs yet", page.List.EmptyState!.ShownTitle);
        var findings = LayoutAudit.Run(w).Where(f => !f.Contains("ViewboxContainer", StringComparison.Ordinal)).ToList();
        Assert.True(findings.Count == 0, string.Join("\n", findings));
        w.Close();
    });
}
