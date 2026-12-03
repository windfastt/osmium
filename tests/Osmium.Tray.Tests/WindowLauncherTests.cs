using Osmium.Desktop.Link;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Tests;

/// <summary>Starting, linking and ending the window process: the whole-path rule, one window at a time, the linger,
/// the failure rules, and one case per race.</summary>
[Collection(TrayCollection.Name)]
public class WindowLauncherTests
{
    private static void Connected(TrayRig rig) => rig.Until(() => rig.Launcher.State == WindowState.Connected, "the window to link");

    // ------------------------------------------------------------------ the whole-path rule

    [Fact]
    public void OnlyTheProgramFoldersWindowIsStartedByWholePath()
    {
        string root = Work.NewFolder();
        string folder = Path.Combine(root, "Osmium"), twin = Path.Combine(root, "Osmium-evil");
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(twin);
        File.WriteAllText(Path.Combine(folder, ProgramFiles.Window), "exe");
        File.WriteAllText(Path.Combine(twin, ProgramFiles.Window), "exe");

        using (var held = ProgramFiles.OpenChecked(folder, ProgramFiles.Window, out var reason))
        {
            Assert.NotNull(held);
            Assert.Null(reason);
            Assert.Equal(Path.GetFullPath(Path.Combine(folder, ProgramFiles.Window)), held.Path);
        }
        Assert.True(ProgramFiles.IsWholePath(Path.Combine(folder, ProgramFiles.Window), folder, ProgramFiles.Window));
        Assert.True(ProgramFiles.IsWholePath(Path.Combine(folder, ProgramFiles.Window).ToUpperInvariant(), folder, ProgramFiles.Window) || !OperatingSystem.IsWindows());
        // The prefix twin, a file outside the folder, another name.
        Assert.False(ProgramFiles.IsWholePath(Path.Combine(twin, ProgramFiles.Window), folder, ProgramFiles.Window));
        Assert.False(ProgramFiles.IsWholePath(Path.Combine(root, ProgramFiles.Window), folder, ProgramFiles.Window));
        Assert.False(ProgramFiles.IsWholePath(Path.Combine(folder, ProgramFiles.Tray), folder, ProgramFiles.Window));
        Assert.Null(ProgramFiles.OpenChecked(Path.Combine(root, "missing"), ProgramFiles.Window, out var missing));
        Assert.NotNull(missing);
    }

    [Fact]
    public void AWindowReachedThroughALinkIsRefused()
    {
        string root = Work.NewFolder();
        string real = Path.Combine(root, "real"), folder = Path.Combine(root, "Osmium"), linked = Path.Combine(root, "linked");
        Directory.CreateDirectory(real);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(real, ProgramFiles.Window), "exe");
        try
        {
            File.CreateSymbolicLink(Path.Combine(folder, ProgramFiles.Window), Path.Combine(real, ProgramFiles.Window));
            Directory.CreateSymbolicLink(linked, real);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This account may not create symbolic links: " + e.Message);
        }
        Assert.Null(ProgramFiles.OpenChecked(folder, ProgramFiles.Window, out var fileLink));
        Assert.NotNull(fileLink);
        Assert.Null(ProgramFiles.OpenChecked(linked, ProgramFiles.Window, out var folderLink));
        Assert.NotNull(folderLink);
    }

    [Fact]
    public void TheCheckedFileIsHeldWithoutWriteOrDeleteSharingUntilTheStart()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("File sharing modes are Windows' own; Linux has advisory locks only.");
        string folder = Work.NewFolder();
        string exe = Path.Combine(folder, ProgramFiles.Window);
        File.WriteAllText(exe, "exe");
        using var held = ProgramFiles.OpenChecked(folder, ProgramFiles.Window, out _);
        Assert.NotNull(held);
        Assert.ThrowsAny<IOException>(() => new FileStream(exe, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose());
        Assert.ThrowsAny<IOException>(() => File.Delete(exe));
        using (new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read)) { } // reading stays possible
    }

    // ------------------------------------------------------------------ one window at a time

    [Fact]
    public void TheServerListensBeforeTheStartAndNothingStartsWithTheTray()
    {
        using var rig = new TrayRig();
        Assert.True(rig.Listener.Listening);
        Assert.Empty(rig.Starter.Processes); // --tray starts only the tray process
        rig.Host.ShowMain();
        Connected(rig);
        Assert.Equal("start Osmium.Test.link (listening: True)", rig.Starter.Log[0]);
    }

    [Fact]
    public void ASecondWindowProcessIsRefusedAtOnceAndOnlyOneRuns()
    {
        using var rig = new TrayRig();
        rig.Host.ShowMain();
        Connected(rig);
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        rig.Listener.Connect(new LinkPeer(tray, 4242));
        var second = FakeWindow.On(window, new Hello(LinkProtocol.Version, LinkClient.Build, LinkMode.Normal, 4242));
        rig.Until(() => second.GotBusy, "the busy answer");
        Assert.Single(rig.Starter.Processes);
        Assert.Equal(WindowState.Connected, rig.Launcher.State);
    }

    [Fact]
    public void AWindowTheTrayDidNotStartIsAdoptedOnlyWhenTheTrayHasNoChild()
    {
        using var rig = new TrayRig();
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        rig.Listener.Connect(new LinkPeer(tray, 777));
        rig.Loop.Pump();
        var adopted = FakeWindow.On(window, new Hello(LinkProtocol.Version, LinkClient.Build, LinkMode.Normal, 777));
        Connected(rig);
        Assert.Contains("attach 777", rig.Starter.Log);
        Assert.Equal(777, rig.Launcher.ProcessId);
        rig.Until(() => adopted.Welcome is { Accepted: true }, "the welcome");
    }

    [Fact]
    public void TheForegroundRightIsGrantedBeforeEachRequestThatShowsSomething()
    {
        using var rig = new TrayRig();
        rig.Host.ShowMain();
        Connected(rig);
        rig.Loop.Run(() => rig.Launcher.OpenArchiveAsync("a.osa"));
        int pid = rig.Launcher.ProcessId;
        var log = rig.Starter.Log;
        Assert.Equal(2, log.Count(l => l == $"foreground {pid}"));
        Assert.Equal(["show Compress", "open a.osa"], rig.Window.Requests);
    }

    // ------------------------------------------------------------------ races

    [Fact]
    public void RequestsWhileStartingAreAllDeliveredInOrder()
    {
        using var rig = new TrayRig();
        FakeProcess? pending = null;
        rig.Starter.Behaviour = p => { pending = p; return null; }; // started, not linked yet
        var open = rig.Launcher.OpenArchiveAsync("first.osa");
        var add = rig.Launcher.AddPathsAsync(["a.txt", "b.txt"]);
        var ask = rig.Launcher.AskAsync("Extract anyway?", "Extract anyway", "Stop", "photos.zip", false);
        var show = rig.Launcher.ShowAsync("Jobs");
        Assert.Equal(WindowState.Starting, rig.Launcher.State);
        Assert.Single(rig.Starter.Processes);
        pending!.Window = FakeWindow.ConnectNow(rig.Listener, pending);
        pending.Window.Answers.Enqueue(true);
        rig.Until(() => ask.IsCompleted && show.IsCompleted && open.IsCompleted && add.IsCompleted, "the queued requests");
        Assert.True(ask.Completed());
        Assert.Equal(["open first.osa", "add a.txt | b.txt", "ask Extract anyway?", "show Jobs"], pending.Window.Requests);
    }

    [Fact]
    public void AStartWithoutAHandshakeIn15SecondsCountsAsAFailedStart()
    {
        using var rig = new TrayRig();
        rig.Starter.Behaviour = _ => null;
        var ask = rig.Launcher.AskAsync("Q?", "Yes", "No", "job", false);
        rig.Loop.Advance(TimeSpan.FromSeconds(14));
        Assert.False(ask.IsCompleted);
        rig.Loop.Advance(TimeSpan.FromSeconds(2));
        rig.Until(() => ask.IsCompleted, "the safe outcome");
        Assert.False(ask.Completed());
        Assert.True(rig.Starter.Processes[0].Terminated);
        Assert.Equal(1, rig.Launcher.Failures);
        Assert.Equal(WindowState.NotRunning, rig.Launcher.State);
    }

    [Fact]
    public void ThreeFailedStartsStopStartingForQuestionsUntilTheUserOpensIt()
    {
        using var rig = new TrayRig();
        rig.Starter.Fail = true;
        for (int i = 0; i < 3; i++) Assert.False(rig.Loop.Run(() => rig.Launcher.AskAsync("Q?", "Yes", "No", "job", false)));
        Assert.Equal(3, rig.Launcher.Failures);
        int starts = rig.Starter.Log.Count(l => l.StartsWith("start", StringComparison.Ordinal));
        Assert.False(rig.Loop.Run(() => rig.Launcher.AskAsync("Q?", "Yes", "No", "job", false)));
        Assert.Equal(starts, rig.Starter.Log.Count(l => l.StartsWith("start", StringComparison.Ordinal)));
        Assert.Contains(AppLog.Snapshot(), e => e.Message.Contains("safe default", StringComparison.Ordinal));

        rig.Starter.Fail = false;
        rig.Host.ShowMain(); // the user opens it from the menu
        Connected(rig);
        Assert.Equal(0, rig.Launcher.Failures);
    }

    [Fact]
    public void AShowDuringTheTwoPhaseExitStartsANewProcessAfterTheOldOneHasGone()
    {
        using var rig = new TrayRig();
        rig.Loop.Run(() => rig.Launcher.ShowAsync("Compress")); // answered: nothing in flight
        var first = rig.Starter.Processes[0];
        var may = rig.Loop.Run(() => first.Window!.RequestAsync(new MayExitRequest()));
        Assert.True(Assert.IsType<MayExitReply>(may).Yes);
        Assert.Equal(WindowState.Exiting, rig.Launcher.State);
        var show = rig.Launcher.ShowAsync("Archives");
        rig.Loop.Pump();
        Assert.Single(rig.Starter.Processes); // not while the old one still runs
        first.Exit();
        rig.Until(() => show.IsCompleted, "the show in a new process");
        Assert.Equal(2, rig.Starter.Processes.Count);
        Assert.Equal(["show Archives"], rig.Starter.Processes[1].Window!.Requests);
    }

    [Fact]
    public void MayExitIsNoWhileARequestIsInFlight()
    {
        using var rig = new TrayRig();
        rig.Host.ShowMain();
        Connected(rig);
        rig.Window.HoldQuestions = true;
        var ask = rig.Launcher.AskAsync("Q?", "Yes", "No", "job", false);
        rig.Until(() => rig.Window.Requests.Contains("ask Q?"), "the question");
        var may = rig.Loop.Run(() => rig.Window.RequestAsync(new MayExitRequest()));
        Assert.False(Assert.IsType<MayExitReply>(may).Yes);
        Assert.Equal(WindowState.Connected, rig.Launcher.State);
        Assert.False(ask.IsCompleted);
    }

    [Fact]
    public void ExitEndsTheWindowAtOnceAndEndsItAfter10sIfItStays()
    {
        using var rig = new TrayRig();
        rig.Host.ShowMain();
        Connected(rig);
        rig.Loop.Run(rig.Launcher.ExitAsync);
        Assert.Equal("exit", rig.Window.Requests[^1]);
        Assert.Equal(WindowState.NotRunning, rig.Launcher.State);
        Assert.False(rig.Starter.Processes[0].Terminated);

        rig.Host.ShowMain();
        Connected(rig);
        var stubborn = rig.Starter.Processes[1];
        stubborn.Window!.IgnoreExit = true; // it reads the request but does not end
        var exit = rig.Launcher.ExitAsync();
        rig.Until(() => stubborn.Window.Requests.Contains("exit"), "the exit request");
        rig.Loop.Advance(TimeSpan.FromSeconds(9));
        Assert.False(stubborn.Terminated);
        rig.Loop.Advance(TimeSpan.FromSeconds(2));
        rig.Until(() => exit.IsCompleted, "the window to be ended");
        Assert.True(stubborn.Terminated);
    }

    // ------------------------------------------------------------------ the linger

    [Fact]
    public void TheLingerEndsAfterItsTimeOnlyWhenNothingHoldsIt()
    {
        var now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var clock = new LingerClock(LinkProtocol.Linger, () => now);
        Assert.Equal(TimeSpan.FromMinutes(3), LinkProtocol.Linger);
        var window = clock.Hold("window");
        now += TimeSpan.FromMinutes(10);
        Assert.False(clock.Due);
        window.Dispose();
        foreach (var what in new[] { "dialog", "question", "drag", "operation" })
        {
            var hold = clock.Hold(what);
            now += TimeSpan.FromMinutes(5);
            Assert.False(clock.Due, what + " holds the window process");
            hold.Dispose();
        }
        now += TimeSpan.FromMinutes(2.9);
        Assert.False(clock.Due);
        now += TimeSpan.FromMinutes(0.2);
        Assert.True(clock.Due);
        clock.Restart();
        Assert.False(clock.Due);
    }

    [Fact]
    public void TheLingerEndsAtOnceWhenAsked()
    {
        var now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var clock = new LingerClock(LinkProtocol.Linger, () => now);
        var dialog = clock.Hold("dialog");
        clock.EndNow(); // the link broke: due once nothing is open
        Assert.False(clock.Due);
        dialog.Dispose();
        Assert.True(clock.Due);
        clock.Restart();
        _ = clock.Hold("window");
        clock.EndNow(evenIfHeld: true); // Exit, --quit, the end of the session
        Assert.True(clock.Due);
    }
}
