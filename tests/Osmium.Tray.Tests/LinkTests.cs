using System.Text;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Tests;

/// <summary>The link between a real tray host and a window, in memory: the state on connect, changes, requests both
/// ways, the size limits, the rights check and secrets.</summary>
[Collection(TrayCollection.Name)]
public class LinkTests
{
    private static TrayRig Linked(Action<OsmiumSettings>? configure = null)
    {
        var rig = new TrayRig(configure);
        rig.Host.ShowMain();
        rig.Until(() => rig.Launcher.State == WindowState.Connected && rig.Window.Received.Any(m => m is StateComplete), "the state");
        return rig;
    }

    private static LinkMessage Ask(TrayRig rig, LinkMessage request) => rig.Loop.Run(() => rig.Window.RequestAsync(request));

    [Fact]
    public void TheWindowsOwnLinesComeBackToItMarkedAsTheWindows()
    {
        using var rig = Linked();
        rig.Loop.Advance(TimeSpan.FromSeconds(2)); // the timers stop once nothing needs them
        string marker = "line " + Guid.NewGuid().ToString("N");
        rig.Loop.Run(async () => { await rig.Window.SendAsync(new WindowLog([new LogEntry(DateTime.Now, "warn", marker)])); return true; });
        rig.Until(() =>
        {
            rig.Loop.Advance(TimeSpan.FromMilliseconds(100));
            return rig.Window.Received.OfType<LogAppended>().SelectMany(a => a.Entries).Any(e => e.Message == "window: " + marker && e.Level == "warn");
        }, "the line back from the tray's log");
        rig.Loop.Advance(TimeSpan.FromSeconds(2));
        Assert.False(rig.Host.TimersRunning); // and the timers stop again once it is sent
    }

    [Fact]
    public void TheWholeStateIsSentOnConnectPartByPart()
    {
        using var rig = Linked();
        var kinds = rig.Window.Received.TakeWhile(m => m is not StateComplete).Select(m => m.GetType()).ToList();
        Assert.Equal(typeof(Welcome), kinds[0]);
        var parts = kinds.Distinct().Skip(1).ToList();
        Assert.Equal([typeof(JobsPage), typeof(HistoryPage), typeof(SettingsState), typeof(StagingPage), typeof(WatchFoldersPage),
            typeof(ClusterStateMessage), typeof(StatusLine), typeof(LogPage)], parts);
        foreach (var t in new[] { typeof(JobsPage), typeof(HistoryPage), typeof(StagingPage), typeof(WatchFoldersPage), typeof(LogPage) })
            Assert.True(rig.Window.Received.OfType<PagedPart>().Where(p => p.GetType() == t).Last().Last, t.Name + " ends with its last page");
    }

    [Fact]
    public void TheSettingsNeverCarryTheClusterKeyAndRevealReturnsIt()
    {
        const string key = "osk1-marker-cluster-key";
        using var rig = Linked(s => s.Cluster.ClusterKey = key);
        var state = rig.Window.Received.OfType<SettingsState>().Single();
        Assert.True(state.ClusterKeySet);
        Assert.Equal("", state.Settings.Cluster.ClusterKey);
        Assert.Equal(key, Assert.IsType<ClusterKeyReply>(Ask(rig, new RevealClusterKey())).Key);
        Assert.DoesNotContain(rig.Window.Received.OfType<SettingsState>(), s => s.Settings.Cluster.ClusterKey.Length > 0);
    }

    [Fact]
    public void SettingsEditsMergeOnlyTheEditedKeysOverAChangeMadeMeanwhile()
    {
        const string key = "osk1-kept-key";
        using var rig = Linked(s => s.Cluster.ClusterKey = key);
        var working = rig.Window.Received.OfType<SettingsState>().Last().Settings.Clone(); // the window's copy
        working.General.Notifications = NotificationMode.FailuresOnly;
        // Meanwhile the tray menu changes the profile.
        rig.Host.TrayMenu.Items.Single(i => i.Text == "Default &profile").Submenu!.Single(p => p.Text == "Ultra").Invoke!();
        var reply = Assert.IsType<ApplySettingsReply>(Ask(rig, new ApplySettings(new SettingsChange(working, ["General.Notifications"]))));
        Assert.True(reply.Saved, string.Join("; ", reply.Errors));
        Assert.Equal(NotificationMode.FailuresOnly, rig.Host.Settings.General.Notifications);
        Assert.Equal(ProfileName.Ultra, rig.Host.Settings.Compression.Profile);
        Assert.Equal(key, rig.Host.Settings.Cluster.ClusterKey); // an empty key from a change that did not edit it is never taken
        rig.Until(() => rig.Window.Received.OfType<SettingsState>().Last().Settings.General.Notifications == NotificationMode.FailuresOnly, "the push");

        var bad = Assert.IsType<ApplySettingsReply>(Ask(rig, new ApplySettings(new SettingsChange(working, ["No.Such.Setting"]))));
        Assert.False(bad.Saved);
    }

    [Fact]
    public void EveryStateChangeArrivesAndProgressIsCoalesced()
    {
        var feed = new JobFeed();
        var t = DateTime.UnixEpoch;
        JobSnapshot Job(JobState state, double fraction) => new(Guid.Empty, "a.osa", JobKind.Compress, state, "Compressing", fraction,
            (long)(fraction * 100), 0, 100, TimeSpan.Zero, null, null, null, "a.osa", t, []);
        Assert.IsType<JobChanged>(Assert.Single(feed.Changes([Job(JobState.Queued, 0)])));
        Assert.IsType<JobChanged>(Assert.Single(feed.Changes([Job(JobState.Running, 0)])));
        // Many progress updates between two ticks: one message with the latest.
        var progress = Assert.IsType<JobProgress>(Assert.Single(feed.Changes([Job(JobState.Running, 0.7)])));
        Assert.Equal(0.7, progress.Fraction);
        Assert.Empty(feed.Changes([Job(JobState.Running, 0.7)]));
        Assert.IsType<JobChanged>(Assert.Single(feed.Changes([Job(JobState.Paused, 0.7)])));
        Assert.IsType<JobChanged>(Assert.Single(feed.Changes([Job(JobState.Completed, 1)])));
        Assert.Equal(TimeSpan.FromMilliseconds(100), LinkProtocol.ProgressInterval); // ten a second at most
    }

    [Fact]
    public void JobsTheWindowQueuesRunInTheTrayAndTheirChangesArrive()
    {
        using var rig = Linked();
        var reply = Assert.IsType<EnqueueReply>(Ask(rig, new EnqueueJob(new JobRequest { Kind = JobKind.Test, Inputs = [Path.Combine(rig.Folder, "x.osa")] })));
        rig.Until(() => rig.Window.Received.OfType<JobChanged>().Any(c => c.Job.Id == reply.Job && c.Job.State == JobState.Queued), "the queued state");
        rig.Until(() => { rig.Loop.Advance(TimeSpan.FromMilliseconds(100)); return rig.Window.Received.OfType<JobChanged>().Any(c => c.Job.Id == reply.Job && c.Job.State == JobState.Failed); },
            "the failed state");
        var log = Assert.IsType<JobLogReply>(Ask(rig, new JobLogRequest(reply.Job, 0)));
        Assert.True(log.Last);
    }

    [Fact]
    public void AStateWithHostileNamesAndALongLogStillConnectsAndNoMessageIsTooLarge()
    {
        long? oversized = null;
        WindowSession.Oversized = (_, size) => oversized = size;
        try
        {
            AppLog.Reset();
            string huge = new('n', 64 << 10);
            for (int i = 0; i < AppLog.Capacity; i++) AppLog.Info(huge);
            using var rig = Linked();
            Assert.Null(oversized);
            var pages = rig.Window.Received.OfType<LogPage>().ToList();
            Assert.Equal(AppLog.Capacity, pages.Sum(p => p.Entries.Count)); // every entry arrived
            Assert.True(pages.Count > 1);
            Assert.All(pages.SelectMany(p => p.Entries), e => Assert.True(Encoding.UTF8.GetByteCount(e.Message) <= LinkProtocol.MaxLogMessage));
        }
        finally { WindowSession.Oversized = null; AppLog.Reset(); }

        // 200 left-out entries whose names are 65,535 bytes each, in a job snapshot.
        string name = new('z', 65_535);
        var job = new JobSnapshot(Guid.NewGuid(), name, JobKind.Extract, JobState.Completed, "Done", 1, 1, 1, 1, TimeSpan.Zero, null, name, name, name,
            DateTime.UnixEpoch, Enumerable.Repeat(name, 300).ToList()) { LeftOut = 300, LeftOutDetails = Enumerable.Repeat(name, 300).ToList() };
        var capped = LinkLimits.Cap(job);
        Assert.Equal(LinkProtocol.MaxLeftOutLines + 1, capped.LeftOutDetails.Count);
        Assert.Contains("100 more", capped.LeftOutDetails[^1], StringComparison.Ordinal);
        Assert.Empty(capped.Log);
        var jobPages = LinkLimits.Pages(Enumerable.Repeat(capped, 50).ToList(), (items, p, last) => new JobsPage(items) { Page = p, Last = last }).ToList();
        Assert.All(jobPages, p => Assert.True(LinkCodec.Encode(p).Length <= LinkProtocol.MaxMessage));
        Assert.Equal(50, jobPages.Sum(p => p.Jobs.Count));
        Assert.True(jobPages[^1].Last);
        Assert.All(jobPages.SkipLast(1), p => Assert.False(p.Last));
    }

    [Fact]
    public void AMessageOverTheLimitIsNotSentAndTheLinkStaysUp()
    {
        long? oversized = null;
        WindowSession.Oversized = (_, size) => oversized = size;
        try
        {
            using var rig = Linked();
            var tooBig = rig.Launcher.AskAsync(new string('q', LinkProtocol.MaxMessage), "Yes", "No", "job", false);
            rig.Until(() => tooBig.IsCompleted, "the refused question's safe outcome");
            Assert.False(tooBig.Completed());
            Assert.True(oversized > LinkProtocol.MaxMessage);
            rig.Window.Answers.Enqueue(true);
            Assert.True(rig.Loop.Run(() => rig.Launcher.AskAsync("Still there?", "Yes", "No", "job", false)));
        }
        finally { WindowSession.Oversized = null; }
    }

    [Fact]
    public void AVersionMismatchOrASelfTestRequestFromANormalTrayIsRefused()
    {
        using var rig = new TrayRig();
        rig.Starter.Behaviour = p => FakeWindow.ConnectNow(rig.Listener, p, new Hello(LinkProtocol.Version, "0.0.0-other", LinkMode.Normal, p.Id));
        rig.Host.ShowMain();
        rig.Until(() => rig.Window.Welcome is not null, "the answer");
        Assert.False(rig.Window.Welcome!.Accepted);
        Assert.Equal(PeerRights.Mismatch, LinkRefusal.UserText(rig.Window.Welcome.Reason));

        rig.Starter.Processes[0].Exit();
        rig.Starter.Behaviour = p => FakeWindow.ConnectNow(rig.Listener, p, new Hello(LinkProtocol.Version, LinkClient.Build, LinkMode.SelfTest, p.Id));
        rig.Until(() => rig.Launcher.State == WindowState.NotRunning, "the first window to be gone");
        rig.Host.ShowMain();
        rig.Until(() => rig.Starter.Processes.Count == 2 && rig.Window.Welcome is not null, "the second answer");
        Assert.False(rig.Window.Welcome!.Accepted);
        Assert.StartsWith(LinkRefusal.Mode, rig.Window.Welcome.Reason, StringComparison.Ordinal);
        Assert.Contains(AppLog.Snapshot(), e => e.Message.StartsWith("A window process was refused: mode", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnknownMessageKindClosesTheLink()
    {
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => LinkCodec.Decode("{\"message\":\"format-disk\",\"id\":1}"u8));
        var transport = new ThrowingTransport();
        using var rig = new TrayRig();
        rig.Listener.Connect(new LinkPeer(transport, 99));
        rig.Until(() => transport.Disposed, "the link to close");
        Assert.Contains(AppLog.Snapshot(), e => e.Message.Contains("a message Osmium does not know", StringComparison.Ordinal));
    }

    private sealed class ThrowingTransport : ILinkTransport
    {
        private int _reads;
        public bool Disposed { get; private set; }
        public Task SendAsync(LinkMessage message, CancellationToken ct = default) => Task.CompletedTask;
        public Task<LinkMessage?> ReceiveAsync(CancellationToken ct = default) =>
            _reads++ == 0 ? Task.FromResult<LinkMessage?>(new Hello(LinkProtocol.Version, LinkClient.Build, LinkMode.Normal, 99))
            : Task.FromException<LinkMessage?>(new System.Text.Json.JsonException("unknown kind"));
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    [Fact]
    public void APeerWithOtherRightsIsRefused()
    {
        string folder = Work.NewFolder();
        string window = Path.Combine(folder, ProgramFiles.Window);
        var self = new PeerIdentity(Path.Combine(folder, ProgramFiles.Tray), 1, 0x2000, false);
        Assert.Null(PeerRights.Check(self, new PeerIdentity(window, 1, 0x2000, false), folder, ProgramFiles.Window));
        Assert.Contains("integrity", PeerRights.Check(self, new PeerIdentity(window, 1, 0x3000, false), folder, ProgramFiles.Window), StringComparison.Ordinal);
        Assert.Contains("administrator", PeerRights.Check(self, new PeerIdentity(window, 1, 0x2000, true), folder, ProgramFiles.Window), StringComparison.Ordinal);
        Assert.Contains("session", PeerRights.Check(self, new PeerIdentity(window, 2, 0x2000, false), folder, ProgramFiles.Window), StringComparison.Ordinal);
        Assert.Contains("program folder", PeerRights.Check(self, new PeerIdentity(Path.Combine(folder + "-evil", ProgramFiles.Window), 1, 0x2000, false), folder, ProgramFiles.Window), StringComparison.Ordinal);
        Assert.NotNull(PeerRights.Check(self, null, folder, ProgramFiles.Window));
        Assert.Equal(PeerRights.DifferentRights, LinkRefusal.UserText(LinkRefusal.Rights + ": elevated"));
    }

    [Fact]
    public void AMarkerSecretInEveryMessageKindNeverReachesALogLineOrABalloon()
    {
        const string secret = "marker-secret-8086";
        using var rig = Linked(s => s.Security.RememberForSession = true);
        AppLog.Reset();
        foreach (var m in LinkSamples.All(secret).Where(LinkCodec.IsSecret))
            Assert.DoesNotContain(secret, LinkCodec.Describe(m, LinkCodec.Encode(m).Length), StringComparison.Ordinal);

        string archive = Path.Combine(rig.Folder, "s.osa");
        rig.Loop.Run(() => rig.Window.SendAsync(new RememberPassword(archive, secret)));
        rig.Until(() => rig.Host.CachedPassword(archive) == secret, "the remembered password");
        Assert.Equal(secret, Assert.IsType<CachedPasswordReply>(Ask(rig, new CachedPasswordRequest(archive))).Password);
        var job = Assert.IsType<EnqueueReply>(Ask(rig, new EnqueueJob(new JobRequest { Kind = JobKind.Test, Inputs = [archive], Password = secret })));
        rig.Until(() => rig.Host.Jobs.Snapshot().Single(j => j.Id == job.Job).State is JobState.Failed or JobState.Completed, "the job");
        Ask(rig, new SaveClusterKey(secret));
        rig.Loop.Run(() => rig.Window.SendAsync(new NotifyRequest(NotifyKind.Info, "Done", "ok", null)));
        rig.Loop.Advance(TimeSpan.FromSeconds(3));

        Assert.DoesNotContain(AppLog.Snapshot(), e => e.Message.Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Icon.Balloons, b => (b.Title + b.Body).Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Window.Received.OfType<JobChanged>(), c => (c.Job.Error ?? "").Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public void TwoQuestionsAskedAtOnceArriveInOrder()
    {
        using var rig = Linked();
        rig.Window.Answers.Enqueue(true);
        rig.Window.Answers.Enqueue(false);
        var first = rig.Launcher.AskAsync("First?", "Yes", "No", "job one", false);
        var second = rig.Launcher.AskAsync("Second?", "Yes", "No", "job two", false);
        rig.Until(() => first.IsCompleted && second.IsCompleted, "the answers");
        Assert.True(first.Completed());
        Assert.False(second.Completed());
        Assert.Equal(["ask First?", "ask Second?"], rig.Window.Requests.Where(r => r.StartsWith("ask", StringComparison.Ordinal)));
    }

    [Fact]
    public void RulesAndKeyRefusalsArriveAsRefusalsAndASavedRulesFileIsAnnounced()
    {
        using var rig = Linked();
        // A rules file too large to edit: a refusal with the reason, never an empty document.
        Directory.CreateDirectory(Path.GetDirectoryName(Desktop.Settings.AppPaths.RulesFile)!);
        try
        {
            using (var f = new FileStream(Desktop.Settings.AppPaths.RulesFile, FileMode.Create)) f.SetLength(LinkProtocol.MaxMessage);
            Assert.Contains("too large", Assert.IsType<Failed>(Ask(rig, new LoadRules())).Reason, StringComparison.Ordinal);
            // A document the rules reader refuses gets an answer (never a window left waiting).
            Assert.IsType<Failed>(Ask(rig, new SaveRules("{ \"rules\": [ { \"match\": 5 } ] ")));
            Assert.IsType<Failed>(Ask(rig, new SaveRules("not json")));
            // An invalid cluster key is refused with its reason.
            Assert.IsType<Failed>(Ask(rig, new SaveClusterKey("not a key")));
            // A saved rules file is announced to the window.
            Assert.IsType<Done>(Ask(rig, new SaveRules(new Core.Planning.RuleSet().ToJson())));
            rig.Until(() => rig.Window.Received.OfType<RulesChanged>().Any(), "the rules-changed message");
        }
        finally { File.Delete(Desktop.Settings.AppPaths.RulesFile); }
    }

    [Fact]
    public void SelfTestRequestsAreRefusedOutsideASelfTestRun()
    {
        using var rig = Linked();
        bool called = false;
        rig.Host.SelfTestHandler = _ => { called = true; return new Done(); };
        Assert.IsType<Failed>(Ask(rig, new SelfTestRequest("shoot-tray-menu", "tray-menu.png")));
        Assert.IsType<Failed>(Ask(rig, new SelfTestRequest("hand-over", "0")));
        Assert.False(called);
    }

    [Fact]
    public void TheTrayChecksOfASelfTestRunReportEachPath()
    {
        var lines = new List<string>();
        SelfTest.TraySteps.Line = lines.Add;
        try
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "test-work", "tray-steps-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(dir);
            string there = Path.Combine(dir, "there.txt"), gone = Path.Combine(dir, "gone.txt");
            File.WriteAllText(there, "x");
            Assert.True(SelfTest.TraySteps.Run($"ExpectFilesExist: {there}"));
            Assert.True(SelfTest.TraySteps.Run($"ExpectFilesGone: {gone}"));
            Assert.True(SelfTest.TraySteps.Run($"ExpectFilesExist: {there}|{gone}"));
            Assert.True(SelfTest.TraySteps.Run("KillWindowWithPendingQuestion: 0f8fad5b-d9cb-469f-a165-70867728950e"));
            Assert.False(SelfTest.TraySteps.Run("NoSuchCheck: x"));
            Assert.StartsWith("ok", lines[0], StringComparison.Ordinal);
            Assert.StartsWith("ok", lines[1], StringComparison.Ordinal);
            Assert.StartsWith("FAIL", lines[2], StringComparison.Ordinal);
            Assert.StartsWith("skip", lines[3], StringComparison.Ordinal); // no window process runs here
            Assert.StartsWith("FAIL", lines[4], StringComparison.Ordinal);
            Directory.Delete(dir, recursive: true);
        }
        finally { SelfTest.TraySteps.Line = null; }
    }

    [Fact]
    public void ASelfTestRunNamesItsOutputAndTheme()
    {
        var cmd = Desktop.Shell.AppCommand.Parse(["--selftest-ui", "out", "dark"]);
        Assert.Equal(("selftest", "out"), (cmd.Kind, cmd.Arg));
        Assert.Equal(["dark"], cmd.Paths!);
        Assert.Null(Desktop.Shell.AppCommand.Parse(["--selftest-ui", "out"]).Paths);
    }

    [Fact]
    public void ExitNamesTheWindowsRunningOperations()
    {
        var window = new RecordingWindow { RunningOperations = ["Lab run"] };
        using var rig = new TrayRig(window: window);
        window.Answers.Enqueue(false);
        Assert.False(rig.Loop.Run(() => rig.Host.ExitAppAsync(confirm: true)));
        Assert.Contains("Lab run is still running. Exiting stops it.", window.Requests[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void AnExplorerBurstOfLongPathsIsSentInSeveralMessages()
    {
        var paths = Enumerable.Range(0, 2000).Select(i => new string('p', 1000) + i).ToList();
        var chunks = LinkProtocol.PathChunks(paths).ToList();
        Assert.True(chunks.Count > 1);
        Assert.Equal(paths, chunks.SelectMany(c => c));
        Assert.All(chunks, c => Assert.True(LinkCodec.Encode(new AddPaths(c)).Length <= LinkProtocol.MaxMessage));
    }
}
