using Osmium.Desktop.Link;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Tests;

/// <summary>When the window process crashes or stops responding, every pending request gets its safe outcome and the
/// jobs go on.</summary>
[Collection(TrayCollection.Name)]
public class CrashTests
{
    private static TrayRig Linked()
    {
        var rig = new TrayRig();
        rig.Host.ShowMain();
        rig.Until(() => rig.Launcher.State == WindowState.Connected, "the window to link");
        rig.Window.HoldQuestions = true;
        return rig;
    }

    [Fact]
    public void AWindowThatEndsWithQuestionsPendingGivesEachItsSafeOutcome()
    {
        using var rig = Linked();
        var ask = rig.Launcher.AskAsync("Extract anyway?", "Extract anyway", "Stop", "photos.zip", false);
        var password = rig.Launcher.AskPasswordAsync("Password for a.osa", false, false);
        var save = rig.Launcher.PickSaveFileAsync("Save", "a.osa", []);
        var files = rig.Launcher.PickFilesAsync("Open", [], true);
        rig.Until(() => rig.Window.Requests.Count(r => r.StartsWith("pick", StringComparison.Ordinal)) == 2, "the questions to arrive");

        rig.Starter.Processes[0].Exit(); // a native crash
        rig.Until(() => ask.IsCompleted && password.IsCompleted && save.IsCompleted && files.IsCompleted, "the safe outcomes");
        Assert.False(ask.Completed());     // Stop: writes nothing
        Assert.Null(password.Completed()); // cancelled: the job is canceled, nothing written
        Assert.Null(save.Completed());     // cancelled: nothing queued
        Assert.Empty(files.Completed());
        rig.Until(() => rig.Launcher.State == WindowState.NotRunning, "the window to be gone");
        var balloon = Assert.Single(rig.Icon.Balloons);
        Assert.Equal("Osmium's window closed unexpectedly.", balloon.Title);
        Assert.Contains(AppLog.Snapshot(), e => e.Message.Contains("closed unexpectedly", StringComparison.Ordinal));

        // The next request starts a new window process; the tray never restarts it by itself.
        Assert.Single(rig.Starter.Processes);
        rig.Host.ShowMain();
        rig.Until(() => rig.Launcher.State == WindowState.Connected, "a new window");
        Assert.Equal(2, rig.Starter.Processes.Count);
    }

    [Fact]
    public void AWindowThatEndsWithNothingPendingIsNotAnnounced()
    {
        using var rig = Linked();
        rig.Starter.Processes[0].Exit();
        rig.Until(() => rig.Launcher.State == WindowState.NotRunning, "the window to be gone");
        Assert.Empty(rig.Icon.Balloons);
    }

    [Fact]
    public void AHungWindowWithAQuestionPendingGetsTheSafeOutcomeAfter15SecondsAndCanBeClosed()
    {
        using var rig = Linked();
        rig.Window.Hung = true;
        var ask = rig.Launcher.AskAsync("Overwrite?", "Overwrite", "Keep", "a.osa", false);
        rig.Until(() => rig.Window.Requests.Contains("ask Overwrite?"), "the question");
        for (int i = 0; i < 2; i++) { rig.Loop.Advance(LinkProtocol.HeartbeatInterval); rig.Loop.PumpUntil(() => false, TimeSpan.FromMilliseconds(30)); }
        Assert.False(ask.IsCompleted);
        rig.Loop.Advance(LinkProtocol.HeartbeatInterval);
        rig.Until(() => ask.IsCompleted, "the safe outcome");
        Assert.False(ask.Completed());
        var balloon = Assert.Single(rig.Icon.Balloons);
        Assert.Equal("Osmium's window is not responding.", balloon.Title);

        // A question while it hangs is not sent to it.
        Assert.False(rig.Loop.Run(() => rig.Launcher.AskAsync("Again?", "Yes", "No", "a.osa", false)));

        rig.Events.OnBalloonShown();
        rig.Events.OnBalloonClicked(); // "Close it"
        rig.Until(() => rig.Launcher.State == WindowState.NotRunning, "the window to be ended");
        Assert.True(rig.Starter.Processes[0].Terminated);
    }

    [Fact]
    public void ASlowWindowWithNothingPendingIsLeftAlone()
    {
        using var rig = Linked();
        rig.Window.Hung = true;
        rig.Loop.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(WindowState.Connected, rig.Launcher.State);
        Assert.Empty(rig.Icon.Balloons);
        Assert.False(rig.Starter.Processes[0].Terminated);
    }

    [Fact]
    public void AJobKeepsRunningWhenTheWindowCrashes()
    {
        using var rig = Linked();
        var id = rig.Host.Enqueue(new Desktop.Jobs.JobRequest { Kind = Desktop.Jobs.JobKind.Test, Inputs = [Path.Combine(rig.Folder, "a.osa")] });
        rig.Starter.Processes[0].Exit();
        rig.Until(() => rig.Launcher.State == WindowState.NotRunning, "the window to be gone");
        rig.Until(() => rig.Host.Jobs.Snapshot().Single(j => j.Id == id).State is not (Desktop.Jobs.JobState.Queued or Desktop.Jobs.JobState.Running),
            "the job to finish on its own");
    }
}
