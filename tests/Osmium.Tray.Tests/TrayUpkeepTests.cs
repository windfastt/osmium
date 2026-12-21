using Osmium.Desktop.Ipc;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Tray.Host.Tray;
using Osmium.Tray.Host.Window;
using Osmium.Tray.Platform;

namespace Osmium.Tray.Tests;

/// <summary>The tray's upkeep: power, timers, the watch-folders item and its log files.</summary>
[Collection(TrayCollection.Name)]
public class TrayUpkeepTests
{
    [Fact]
    public void TheTimersRunOnlyWhileSomethingNeedsThem()
    {
        using var rig = new TrayRig(window: new RecordingWindow());
        rig.Loop.Advance(TimeSpan.FromSeconds(2));
        Assert.False(rig.Host.TimersRunning); // idle: nothing polls
        // The job's last events come from the queue's thread after the job is no longer active ("the queue is idle",
        // then "the job finished"); the tray takes each on its loop, and the first wakes the timers to send the log
        // line it writes. Wait for the last one, so all of them are on the loop before the clock moves.
        int finished = 0;
        rig.Host.Jobs.JobFinished += _ => Interlocked.Increment(ref finished);
        rig.Host.HandleMessage(new IpcMessage { Verb = "test", Args = [Path.Combine(rig.Folder, "a.osa")] });
        Assert.True(rig.Host.TimersRunning);
        rig.Loop.Advance(TimeSpan.FromSeconds(1)); // the verb is batched and becomes a job
        rig.Until(() => Volatile.Read(ref finished) == 1, "the job");
        rig.Loop.Advance(TimeSpan.FromSeconds(2));
        Assert.False(rig.Host.TimersRunning);
        Assert.Single(rig.Host.Jobs.Snapshot());
    }

    private static JobSnapshot Job(string name, JobState state) => new(Guid.NewGuid(), name, JobKind.Compress, state, "", 0, 0, 0, 0,
        TimeSpan.Zero, null, null, null, null, DateTime.UnixEpoch, []);

    [Fact]
    public void OnBatteryEachJobIsPausedAndOnlyThoseResumeOnACPower()
    {
        var running = Job("running", JobState.Running);
        var queued = Job("queued", JobState.Queued);
        var mine = Job("mine", JobState.Queued); // paused by the user
        var done = Job("done", JobState.Completed);
        var battery = new HashSet<Guid>();
        var user = new HashSet<Guid> { mine.Id };
        var (pause, resume) = Host.BatteryRule.Step(onBattery: true, pausedAll: false, [running, queued, mine, done], battery, user);
        Assert.Equal(["running", "queued"], pause.Select(j => j.Name));
        Assert.Empty(resume);
        foreach (var j in pause) battery.Add(j.Id);
        Assert.Empty(Host.BatteryRule.Step(true, false, [running, queued, mine, done], battery, user).Pause); // once only
        (pause, resume) = Host.BatteryRule.Step(onBattery: false, pausedAll: false, [running, queued, mine, done], battery, user);
        Assert.Empty(pause);
        Assert.Equal([running.Id, queued.Id], resume);
        Assert.Empty(Host.BatteryRule.Step(true, pausedAll: true, [Job("x", JobState.Running)], new HashSet<Guid>(), new HashSet<Guid>()).Pause); // the user paused all
    }

    [Fact]
    public void BackOnACPowerAfterPauseAllNothingResumes()
    {
        var running = Job("running", JobState.Paused);
        var (pause, resume) = Host.BatteryRule.Step(onBattery: false, pausedAll: true, [running], new HashSet<Guid> { running.Id }, new HashSet<Guid>());
        Assert.Empty(pause);
        Assert.Empty(resume);
    }

    [Fact]
    public void AJobTheUserResumesOnBatteryIsNotPausedAgain()
    {
        var a = Job("a", JobState.Running);
        var b = Job("b", JobState.Running);
        var pauses = new Host.BatteryPauses();
        Assert.Equal(["a", "b"], pauses.Step(onBattery: true, pausedAll: false, [a, b]).Pause.Select(j => j.Name));
        a = a with { State = JobState.Paused };
        b = b with { State = JobState.Paused };
        pauses.Resumed(a.Id, onBattery: true);
        a = a with { State = JobState.Running };
        Assert.Empty(pauses.Step(true, false, [a, b]).Pause); // a runs as the user asked; b stays paused
        pauses.ResumedAll([a.Id, b.Id], onBattery: true);
        b = b with { State = JobState.Running };
        Assert.Empty(pauses.Step(true, false, [a, b]).Pause);
        // On AC power the choice is forgotten: the next time on battery both pause again.
        Assert.Empty(pauses.Step(false, false, [a, b]).Resume);
        Assert.Equal(["a", "b"], pauses.Step(true, false, [a, b]).Pause.Select(j => j.Name));
        // Back on AC power, the battery's pauses are undone.
        Assert.Equal([a.Id, b.Id], pauses.Step(false, false, [a with { State = JobState.Paused }, b with { State = JobState.Paused }]).Resume);
    }

    [Fact]
    public void JobsThatEndedAreForgotten()
    {
        var a = Job("a", JobState.Running);
        var b = Job("b", JobState.Queued);
        var pauses = new Host.BatteryPauses();
        pauses.Step(true, false, [a, b]);
        pauses.Paused(b.Id);
        Assert.Equal(2, pauses.Count);
        pauses.Step(true, false, [a with { State = JobState.Canceled }, b with { State = JobState.Completed }]);
        Assert.Equal(0, pauses.Count);
    }

    [Fact]
    public void AfterAWakeFromSleepAWatchedFileWaitsAWholeSettleTimeAgain()
    {
        string dir = Work.NewFolder();
        using var rig = new TrayRig(s =>
        {
            s.Watch.Enabled = true;
            s.Watch.Folders.Add(new WatchFolderConfig { Path = dir, SettleSeconds = 10 });
        }, window: new RecordingWindow());
        File.WriteAllText(Path.Combine(dir, "a.txt"), "x");
        rig.Until(() => rig.Host.WatchPending == 1, "the file's event");
        // The waiting files are looked at on another thread: each step lets that look end before the clock moves on.
        void Step(double seconds)
        {
            for (double t = 0; t < seconds; t += 0.5)
            {
                rig.Loop.Advance(TimeSpan.FromSeconds(0.5));
                rig.Until(() => !rig.Host.WatchTicking, "the look at the waiting files");
            }
        }
        Step(9);
        Assert.Null(TrayMessages.Dispatch(rig.Events, TrayMessages.WM_POWERBROADCAST, TrayMessages.PBT_APMRESUMEAUTOMATIC, 0, 0));
        Step(2);
        Assert.Equal(1, rig.Host.WatchPending); // without the wake it would be compressed by now
        Assert.Empty(rig.Host.Jobs.Snapshot());
        Step(9);
        rig.Until(() => rig.Host.Jobs.Snapshot().Count == 1, "the file's job");
    }

    [Fact]
    public void AWatchedFileIsNotTakenOnceOsmiumIsExiting()
    {
        string dir = Work.NewFolder();
        string file = Path.Combine(dir, "a.txt");
        File.WriteAllText(file, "x");
        using var rig = new TrayRig(window: new RecordingWindow());
        rig.Loop.Run(() => rig.Host.ExitAppAsync(confirm: false));
        // A look that ended just before the exit hands its file over now: no job can be made, so it must say so (the
        // file then stays waiting for the next start).
        Assert.Throws<InvalidOperationException>(() => rig.Host.TakeWatched(new WatchFolderConfig { Path = dir }, file));
        Assert.Empty(rig.Host.Jobs.Snapshot());
    }

    [Fact]
    public void AWatchFolderListedTwiceIsRefusedWhenTheListIsSaved()
    {
        string dir = Work.NewFolder();
        using var rig = new TrayRig(window: new RecordingWindow());
        var working = rig.Host.Settings.Clone();
        working.Watch.Folders.Add(new WatchFolderConfig { Path = dir });
        working.Watch.Folders.Add(new WatchFolderConfig { Path = dir + Path.DirectorySeparatorChar });
        var reply = rig.Host.ApplySettings(new SettingsChange(working, [SettingsEdits.WatchFolders]));
        Assert.False(reply.Saved);
        Assert.Contains("listed twice", Assert.Single(reply.Errors), StringComparison.Ordinal);
        Assert.Empty(rig.Host.Settings.Watch.Folders);
        working.Watch.Folders.RemoveAt(1);
        Assert.True(rig.Host.ApplySettings(new SettingsChange(working, [SettingsEdits.WatchFolders])).Saved);
        Assert.Single(rig.Host.Settings.Watch.Folders);
    }

    [Fact]
    public void AWatchFolderInsideOsmiumsOwnDataIsRefusedWhenTheListIsSaved()
    {
        using var rig = new TrayRig(window: new RecordingWindow());
        var working = rig.Host.Settings.Clone();
        working.Watch.Folders.Add(new WatchFolderConfig { Path = Path.Combine(AppPaths.Local, "inbox") });
        var reply = rig.Host.ApplySettings(new SettingsChange(working, [SettingsEdits.WatchFolders]));
        Assert.False(reply.Saved);
        Assert.Contains("Osmium's own", Assert.Single(reply.Errors), StringComparison.Ordinal);
        Assert.Empty(rig.Host.Settings.Watch.Folders);
    }

    [Fact]
    public void TheWatchFoldersItemCanBeTurnedOffEvenWithNoFolderListed()
    {
        using var rig = new TrayRig(s => s.Watch.Enabled = true, window: new RecordingWindow());
        var item = rig.Host.TrayMenu.Items.Single(i => i.Text?.StartsWith("&Watch folders", StringComparison.Ordinal) == true);
        Assert.True(item.Enabled);
        Assert.True(item.Checked);
        Assert.Equal("&Watch folders (not running)", item.Text);
        item.Invoke!();
        Assert.False(rig.Host.Settings.Watch.Enabled);
        Assert.False(rig.Host.TrayMenu.Items.Single(i => i.Text == "&Watch folders").Enabled);
    }

    [Fact]
    public void OldLogFilesAreDeletedAndADaysFileStopsAtItsCap()
    {
        Work.Isolate();
        Directory.CreateDirectory(Desktop.Settings.AppPaths.LogDir);
        var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Local);
        string old = LogFile.PathOf(now.AddDays(-(LogFile.KeepDays + 1))), recent = LogFile.PathOf(now.AddDays(-LogFile.KeepDays));
        string other = Path.Combine(Desktop.Settings.AppPaths.LogDir, "notes.log");
        foreach (var f in new[] { old, recent, other }) File.WriteAllText(f, "x");
        LogFile.DeleteOld(now);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other)); // only Osmium's day files

        var day = now.AddDays(1);
        string full = LogFile.PathOf(day);
        using (var f = new FileStream(full, FileMode.Create)) f.SetLength(LogFile.MaxFileBytes);
        LogFile.WriteNow(new LogEntry(day, "info", "one"));
        LogFile.WriteNow(new LogEntry(day, "info", "two"));
        Assert.Equal(LogFile.MaxFileBytes + ("10:00:00.000 [warn] This day's log is full; later lines of the day are not written." + Environment.NewLine).Length,
            new FileInfo(full).Length);
        File.Delete(full);

        // Once the full file is gone, the day's lines are written again.
        LogFile.WriteNow(new LogEntry(day, "info", "three"));
        Assert.Equal("10:00:00.000 [info] three" + Environment.NewLine, File.ReadAllText(full));
        File.Delete(full);
    }
}
