using Osmium.Desktop.Ipc;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Tray;
using Osmium.Tray.Host;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Tests;

/// <summary>The tray host keeps today's tray app's behaviour without a UI framework.</summary>
[Collection(TrayCollection.Name)]
public class TrayHostTests
{
    private static string In(string folder, params string[] parts) => Path.Combine([folder, .. parts]);

    private static void WaitForJobs(TrayRig rig) =>
        rig.Until(() => rig.Host.Jobs.Snapshot().All(j => !j.IsActive), "the jobs to end");

    /// <summary>Whatever copy runs (installed, portable or unpacked anywhere), starting it writes no Run value and no
    /// Explorer key: they are written by setup, or when the user changes them in Settings or repairs them.</summary>
    [Fact]
    public void StartingWritesNeitherTheRunValueNorExplorerKeys()
    {
        using var rig = new TrayRig(s =>
        {
            s.General.StartWithWindows = true;
            s.Integration.ContextMenu = true;
            s.Integration.FileAssociation = true;
        });
        Assert.DoesNotContain(rig.Platform.Calls, c => c == "integration" || c.StartsWith("startup", StringComparison.Ordinal));
    }

    [Fact]
    public void EachVerbReachesTheJobManagerAsToday()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(window: window);
        string a = In(rig.Folder, "photos.osa"), b = In(rig.Folder, "docs.osa"), f = In(rig.Folder, "notes.txt");
        string quick = InvocationCoalescer.ArchiveNameFor([f]);
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("extract-here", null, [a])));
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("extract-to", null, [b])));
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("test", null, [a])));
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("compress-quick", "fast", [f])));
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("compress-dialog", null, [f])));
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("sendto", null, [a, f])));
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("open", null, [a])));
        WaitForJobs(rig);

        var jobs = rig.Host.Jobs.Snapshot();
        Assert.Equal([JobKind.Extract, JobKind.Extract, JobKind.Test, JobKind.Compress], jobs.Select(j => j.Kind));
        Assert.Equal(Path.GetFullPath(rig.Folder), Path.GetFullPath(jobs[0].Output!));
        Assert.Equal(Path.GetFullPath(In(rig.Folder, "docs")), Path.GetFullPath(jobs[1].Output!));
        Assert.Equal(Path.GetFullPath(quick), Path.GetFullPath(jobs[3].Output!));
        Assert.Equal(["add-paths: " + f, "add-paths: " + a + " | " + f, "open-archive: " + a], window.Requests);
    }

    [Fact]
    public void CompressQuickAsksForTheNameWhenTheOutputIsAsk()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(s => s.General.Output = OutputLocation.Ask, window: window);
        string f = In(rig.Folder, "notes.txt");
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("compress-quick", null, [f])));
        Assert.Empty(rig.Host.Jobs.Snapshot()); // cancelled picker: nothing queued
        Assert.Equal(["pick-save: Save the archive as: notes.txt.osa"], window.Requests);
    }

    [Fact]
    public void AFinishedJobRaisesOneBalloonAndAClickSelectsIt()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(window: window);
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("test", null, [In(rig.Folder, "missing.osa")])));
        WaitForJobs(rig);
        rig.Loop.PumpUntil(() => false, TimeSpan.FromMilliseconds(200)); // the finished event is posted
        rig.Loop.Advance(TimeSpan.FromSeconds(2));

        var job = Assert.Single(rig.Host.Jobs.Snapshot());
        Assert.Equal(JobState.Failed, job.State);
        var balloon = Assert.Single(rig.Icon.Balloons);
        var (title, body, error) = TrayText.Completion(job);
        Assert.True(error);
        Assert.Equal((NotifyKind.Error, TrayText.Truncate(title, TrayText.BalloonTitleMax), TrayText.Truncate(body, TrayText.BalloonBodyMax)), balloon);

        rig.Events.OnBalloonShown();
        rig.Events.OnBalloonClicked();
        rig.Loop.Pump();
        Assert.Equal("show: Jobs / " + job.Id.ToString("D"), window.Requests[^1]);
    }

    [Fact]
    public void AToggleWhileTheSettingsCouldNotBeReadKeepsTheUsersValues()
    {
        SettingsStore? store = null;
        using var rig = new TrayRig(window: new RecordingWindow(), store: folder =>
        {
            string file = Path.Combine(folder, "settings.json");
            var mine = new OsmiumSettings();
            mine.Compression.Profile = ProfileName.Ultra;
            mine.General.Theme = ThemeMode.Dark;
            new SettingsStore(file).Save(mine);
            store = new SettingsStore(file);
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) store.Load();
            Assert.True(store.Unreadable);
            return store;
        });
        // The lock is gone; the tray still runs on the defaults it had to use. One toggle is saved over the real file.
        var edit = rig.Host.Settings.Clone();
        edit.Watch.Enabled = !edit.Watch.Enabled;
        rig.Host.SaveSettings(edit);
        var saved = new SettingsStore(store!.Path).Load();
        Assert.Equal(ProfileName.Ultra, saved.Compression.Profile);
        Assert.Equal(ThemeMode.Dark, saved.General.Theme);
        Assert.True(saved.Watch.Enabled);
        Assert.Equal(ProfileName.Ultra, rig.Host.Settings.Compression.Profile);
        Assert.True(rig.Host.Settings.Watch.Enabled);
    }

    [Fact]
    public void AToggleIsNotSavedWhileTheSettingsStillCannotBeRead()
    {
        SettingsStore? store = null;
        FileStream? held = null;
        using var rig = new TrayRig(window: new RecordingWindow(), store: folder =>
        {
            string file = Path.Combine(folder, "settings.json");
            var mine = new OsmiumSettings();
            mine.Compression.Profile = ProfileName.Ultra;
            new SettingsStore(file).Save(mine);
            store = new SettingsStore(file);
            held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            store.Load();
            return store;
        });
        try
        {
            var item = rig.Host.TrayMenu.Items.Single(i => i.Text == "Default &profile").Submenu!.Single(i => i.Text == "Fast");
            item.Invoke!();
            Assert.Contains(rig.Platform.Calls, e => e.StartsWith("error: ", StringComparison.Ordinal) && e.Contains("settings", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(ProfileName.Balanced, rig.Host.Settings.Compression.Profile);
        }
        finally { held!.Dispose(); }
        Assert.Equal(ProfileName.Ultra, new SettingsStore(store!.Path).Load().Compression.Profile);
    }

    [Fact]
    public void AWorkerThatFailsGivesTheBusyStateBack()
    {
        using var taken = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 0);
        taken.Start();
        int port = ((System.Net.IPEndPoint)taken.LocalEndpoint).Port;
        using var key = Osmium.Core.Distributed.ClusterKey.Generate();
        using var rig = new TrayRig(s => { s.Cluster.LendThisPc = true; s.Cluster.ClusterKey = key.ToString(); s.Cluster.WorkerPort = port; },
            window: new RecordingWindow());
        rig.Until(() => rig.Host.WorkerError is not null, "the worker to fail");
        Assert.StartsWith("busy: False", rig.Platform.Calls.Last(e => e.StartsWith("busy: ", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void TurningKeepAwakeOffDuringAJobTakesEffectAtOnce()
    {
        using var rig = new TrayRig(window: new RecordingWindow());
        rig.Host.Jobs.PauseAll(); // the job stays queued
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("test", null, [In(rig.Folder, "missing.osa")])));
        Assert.True(rig.Host.Jobs.AnyActive);
        int before = rig.Platform.Calls.Count;
        var s = rig.Host.Settings.Clone();
        s.Performance.KeepAwake = false;
        rig.Host.SaveSettings(s);
        Assert.Contains("busy: True keep awake: False", rig.Platform.Calls.Skip(before));
        rig.Host.Jobs.ResumeAll();
        WaitForJobs(rig);
    }

    [Fact]
    public void TheClusterFailureIsAnnouncedOnce()
    {
        using var rig = new TrayRig(s => { s.Cluster.LendThisPc = true; s.Cluster.ClusterKey = "not a key"; }, window: new RecordingWindow());
        Assert.NotNull(rig.Host.WorkerError);
        var again = rig.Host.Settings.Clone();
        again.General.OpenFolderWhenDone = !again.General.OpenFolderWhenDone;
        rig.Host.SaveSettings(again);
        rig.Loop.Advance(TimeSpan.FromSeconds(30));
        var balloon = Assert.Single(rig.Icon.Balloons);
        Assert.Equal("Osmium is not lending this PC", balloon.Title);
        Assert.Contains("not lending this PC", rig.Icon.Tooltip, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExitAsksAndExitsOnlyOnExitNamingThePagesWithUnsavedChanges()
    {
        var window = new RecordingWindow { UnsavedPages = ["Settings", "Rules"] };
        using var rig = new TrayRig(window: window);
        window.Answers.Enqueue(false);
        Assert.False(rig.Loop.Run(() => rig.Host.ExitAppAsync(confirm: true)));
        Assert.False(rig.Loop.Quitted);
        string question = TrayText.ExitQuestion(false, ["Settings", "Rules"])!;
        Assert.Equal($"ask: Osmium: {question} [Exit/Keep running]", window.Requests[^1]);
        Assert.Contains("Settings and Rules", question, StringComparison.Ordinal);

        window.Answers.Enqueue(true);
        Assert.True(rig.Loop.Run(() => rig.Host.ExitAppAsync(confirm: true)));
        Assert.True(rig.Loop.Quitted);
        Assert.Equal("exit", window.Requests[^1]);
        Assert.False(rig.Icon.Visible);
    }

    [Fact]
    public void ExitWithNothingToLoseDoesNotAsk()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(window: window);
        Assert.True(rig.Loop.Run(() => rig.Host.ExitAppAsync(confirm: true)));
        Assert.Equal(["exit"], window.Requests);
    }

    [Fact]
    public void PasswordsNeverReachABalloonTheLogOrAnExceptionAndAreRememberedOnlyWhenAsked()
    {
        const string secret = "pw-marker-5150";
        var window = new RecordingWindow();
        using var rig = new TrayRig(s => s.Security.RememberForSession = true, window: window);
        window.Passwords.Enqueue(secret);
        string archive = In(rig.Folder, "secret.osa");
        string? got = null;
        var worker = Task.Run(() => got = rig.Host.AskPassword(archive));
        rig.Until(() => worker.IsCompleted, "the job thread's password");
        Assert.Equal(secret, got);
        Assert.Equal(secret, rig.Host.CachedPassword(archive));
        Assert.Throws<InvalidOperationException>(() => rig.Host.AskPassword(archive)); // the test's thread is the tray's thread
        rig.Host.ForgetPassword(archive);
        Assert.Null(rig.Host.CachedPassword(archive));
        Assert.DoesNotContain(AppLog.Snapshot(), e => e.Message.Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Icon.Balloons, b => b.Title.Contains(secret, StringComparison.Ordinal) || b.Body.Contains(secret, StringComparison.Ordinal));
    }

    /// <summary>A damaged rules.json never stops Osmium from starting, and a rule that cannot be used is left out (and
    /// logged) instead of failing every job it matches.</summary>
    [Fact]
    public void ADamagedRulesFileOrAnUnusableRuleNeitherStopsTheTrayNorFailsJobs()
    {
        Work.Isolate();
        string rules = AppPaths.RulesFile;
        Directory.CreateDirectory(Path.GetDirectoryName(rules)!);
        try
        {
            foreach (var damaged in new[] { "{ \"rules\": [", "{ \"rules\": [ null ] }" })
            {
                File.WriteAllText(rules, damaged);
                AppLog.Reset();
                using var rig = new TrayRig(window: new RecordingWindow());
                Assert.Empty(rig.Host.GlobalRules.Rules);
                Assert.Contains(AppLog.Snapshot(), e => e.Level == "error" && e.Message.StartsWith("rules.json could not be read", StringComparison.Ordinal));
            }

            File.WriteAllText(rules, """
                { "rules": [
                  { "id": "good", "match": { "globs": ["*.txt"] }, "actions": { "pipeline": "store" } },
                  { "id": "bad", "match": { "globs": ["*.log"] }, "actions": { "pipeline": "no-such-method" } }
                ] }
                """);
            AppLog.Reset();
            using (var rig = new TrayRig(window: new RecordingWindow()))
            {
                Assert.Equal(["good"], rig.Host.GlobalRules.Rules.Select(r => r.Id));
                Assert.Contains(AppLog.Snapshot(), e => e.Level == "error" && e.Message.StartsWith("rules.json: bad: pipeline", StringComparison.Ordinal));
            }
        }
        finally { File.Delete(rules); }
    }

    [Fact]
    public void TheEngineFingerprintIsNotComputedAtStartup()
    {
        AppLog.Reset();
        using var rig = new TrayRig(command: new Desktop.Shell.AppCommand("tray"), window: new RecordingWindow());
        rig.Loop.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains(AppLog.Snapshot(), e => e.Message.StartsWith("Osmium started", StringComparison.Ordinal));
        Assert.DoesNotContain(AppLog.Snapshot(), e => e.Message.StartsWith("Engine fingerprint", StringComparison.Ordinal));
    }

    [Fact]
    public void TheMenuHasTodaysItemsInTodaysOrder()
    {
        using var rig = new TrayRig(window: new RecordingWindow());
        var items = rig.Host.TrayMenu.Items;
        Assert.Equal(["Osmium — idle", null, "&Open Osmium", "Compress &files…", "Compress f&older…", "&Extract archive…", null, "Default &profile",
            "&Recent jobs", null, "P&ause all jobs", "&Watch folders", "&Lend this PC to the cluster", null, "&Settings…", "A&bout Osmium…", "E&xit"],
            items.Select(i => i.Text));
        Assert.True(items[2].Default);
        Assert.False(items[0].Enabled);
        var profiles = items[7].Submenu!;
        Assert.Equal(Enum.GetNames<ProfileName>(), profiles.Select(p => p.Text));
        Assert.Single(profiles, p => p.Checked);
        Assert.Equal(["(none)", null, "Show &all jobs"], items[8].Submenu!.Select(i => i.Text));
        Assert.False(items[11].Enabled); // no watch folders
        Assert.False(items[12].Enabled); // no cluster key

        profiles.Single(p => p.Text == "Max").Invoke!();
        Assert.Equal(ProfileName.Max, rig.Host.Settings.Compression.Profile);
        Assert.True(rig.Host.TrayMenu.Items[7].Submenu!.Single(p => p.Text == "Max").Checked);
    }

    [Fact]
    public void JobNamesWithAmpersandsShowAsTyped()
    {
        using var rig = new TrayRig(window: new RecordingWindow());
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("test", null, [In(rig.Folder, "Tom & Jerry.osa")])));
        WaitForJobs(rig);
        Assert.StartsWith("Tom && Jerry.osa", rig.Host.TrayMenu.Items[8].Submenu![0].Text, StringComparison.Ordinal);
    }
}
