using Osmium.Desktop.Link;
using Osmium.Tray.Host;
using Osmium.Tray.Host.Tray;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Tests;

/// <summary>The hidden tray window's messages, from a fake message source, and the one tray thread.</summary>
[Collection(TrayCollection.Name)]
public class TrayWindowTests
{
    private const uint TaskbarCreated = 0xC0DE;

    [Fact]
    public void TaskbarCreatedAddsTheIconAgainAndLogsIt()
    {
        using var rig = new TrayRig(window: new RecordingWindow());
        rig.Icon.AddSucceeds = false;
        Assert.Equal(0, TrayMessages.Dispatch(rig.Events, TaskbarCreated, 0, 0, TaskbarCreated));
        Assert.False(rig.Icon.Visible); // the taskbar is not ready yet: tried again every second
        rig.Loop.Advance(TrayHost.IconRetry * 3);
        Assert.False(rig.Icon.Visible);
        rig.Icon.AddSucceeds = true;
        rig.Loop.Advance(TrayHost.IconRetry);
        Assert.True(rig.Icon.Visible);
        Assert.Equal(1 + 5, rig.Icon.Calls.Count(c => c == "add"));
        Assert.Contains(AppLog.Snapshot(), e => e.Message == "Notification-area icon added again after Explorer restarted");
        rig.Loop.Advance(TrayHost.IconRetry * 5);
        Assert.Equal(1 + 5, rig.Icon.Calls.Count(c => c == "add")); // no more tries once it is there

        // Windows keeps refusing: the tries stop, and the next restart tries again.
        rig.Icon.AddSucceeds = false;
        TrayMessages.Dispatch(rig.Events, TaskbarCreated, 0, 0, TaskbarCreated);
        rig.Loop.Advance(TrayHost.IconRetry * (TrayHost.IconAttempts + 5));
        Assert.Equal(1 + 5 + TrayHost.IconAttempts, rig.Icon.Calls.Count(c => c == "add"));
    }

    [Fact]
    public void AThemeOrContrastChangeReappliesTheMenusMode()
    {
        using var rig = new TrayRig(window: new RecordingWindow());
        Assert.Null(TrayMessages.Dispatch(rig.Events, TrayMessages.WM_SETTINGCHANGE, 0, 0, TaskbarCreated, "ImmersiveColorSet"));
        TrayMessages.Dispatch(rig.Events, TrayMessages.WM_SETTINGCHANGE, 0x0043, 0, TaskbarCreated); // SPI_SETHIGHCONTRAST
        TrayMessages.Dispatch(rig.Events, TrayMessages.WM_SETTINGCHANGE, 0, 0, TaskbarCreated, "Environment"); // not a theme
        TrayMessages.Dispatch(rig.Events, TrayMessages.WM_THEMECHANGED, 0, 0, TaskbarCreated);
        TrayMessages.Dispatch(rig.Events, TrayMessages.WM_SYSCOLORCHANGE, 0, 0, TaskbarCreated);
        TrayMessages.Dispatch(rig.Events, TrayMessages.WM_DISPLAYCHANGE, 0, 0, TaskbarCreated); // another display or DPI:
        TrayMessages.Dispatch(rig.Events, TrayMessages.WM_DPICHANGED, 0, 0, TaskbarCreated);    // the frames are drawn again
        Assert.Equal(6, rig.Platform.Calls.Count(c => c == "menu theme"));
    }

    [Fact]
    public void TheEndOfTheSessionStopsJobsCleanlyRemovesTheIconAndEndsTheWindow()
    {
        using var rig = new TrayRig();
        rig.Host.ShowMain();
        rig.Until(() => rig.Launcher.State == WindowState.Connected, "the window");
        Assert.Equal(1, TrayMessages.Dispatch(rig.Events, TrayMessages.WM_QUERYENDSESSION, 0, (nint)TrayMessages.EndSessionCloseApp, TaskbarCreated));
        Assert.False(rig.Loop.Quitted);
        TrayMessages.Dispatch(rig.Events, TrayMessages.WM_ENDSESSION, 1, 0, TaskbarCreated);
        Assert.True(rig.Loop.Quitted);
        Assert.False(rig.Icon.Visible);
        Assert.Contains("exit", rig.Window.Requests);
        Assert.True(rig.Starter.Processes[0].Exited.IsCompleted);
        Assert.False(rig.Starter.Processes[0].Terminated); // it exited on its own, in time
        Assert.Contains(AppLog.Snapshot(), e => e.Message.StartsWith("The Windows session ends", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEndSessionThatWasCancelledChangesNothing()
    {
        using var rig = new TrayRig(window: new RecordingWindow());
        TrayMessages.Dispatch(rig.Events, TrayMessages.WM_ENDSESSION, 0, 0, TaskbarCreated);
        Assert.False(rig.Loop.Quitted);
        Assert.True(rig.Icon.Visible);
    }

    [Fact]
    public void PostedWorkAndTimersRunOnTheOneTrayThreadInOrder()
    {
        var loop = new ManualTrayLoop();
        var order = new List<string>();
        var threads = new HashSet<int>();
        void Note(string what) { order.Add(what); threads.Add(Environment.CurrentManagedThreadId); }
        loop.Every(TimeSpan.FromMilliseconds(500), () => Note("refresh"));
        loop.Every(TimeSpan.FromMilliseconds(100), () => Note("shell"));
        loop.After(TimeSpan.FromMilliseconds(1500), () => Note("aggregate"));
        var fromJobs = Task.Run(() => { loop.Post(() => Note("job finished")); loop.Post(() => Note("busy")); }, TestContext.Current.CancellationToken);
        Assert.True(SpinWait.SpinUntil(() => fromJobs.IsCompleted, TimeSpan.FromSeconds(10)));
        loop.Pump();
        loop.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(["job finished", "busy", "shell", "shell", "shell", "shell", "refresh", "shell"], order); // same time: started first runs first
        loop.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, order.Count(o => o == "aggregate"));
        Assert.Single(threads);

        // Send from another thread waits for the loop to run it.
        int ran = 0;
        var sender = Task.Run(() => loop.Send(_ => ran = Environment.CurrentManagedThreadId, null), TestContext.Current.CancellationToken);
        Assert.True(loop.PumpUntil(() => sender.IsCompleted));
        Assert.Equal(Environment.CurrentManagedThreadId, ran);
    }

    [Fact]
    public void TheTraysMessagesPassUnhandledOnesToWindows()
    {
        using var rig = new TrayRig(window: new RecordingWindow());
        Assert.Null(TrayMessages.Dispatch(rig.Events, 0x0001 /* WM_CREATE */, 0, 0, TaskbarCreated));
    }
}

/// <summary>The tray process loads no UI framework: none is in its package closure.</summary>
public class NoUiFrameworkTests
{
    [Fact]
    public void TheTrayProjectsLockFileHasNoUiFramework()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Osmium.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        string lockFile = File.ReadAllText(Path.Combine(dir, "src", "Osmium.Tray", "packages.lock.json"));
        foreach (var name in new[] { "Avalonia", "SkiaSharp", "HarfBuzzSharp", "ANGLE", "Microsoft.WindowsDesktop", "System.Windows.Forms" })
            Assert.DoesNotContain(name, lockFile, StringComparison.OrdinalIgnoreCase);
        string project = File.ReadAllText(Path.Combine(dir, "src", "Osmium.Tray", "Osmium.Tray.csproj"));
        Assert.Contains("<UseWindowsForms>false</UseWindowsForms>", project, StringComparison.Ordinal);
        Assert.Contains("<UseWPF>false</UseWPF>", project, StringComparison.Ordinal);
    }
}
