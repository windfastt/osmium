using Osmium.Desktop.Link;
using Osmium.Desktop.Tray;
using Osmium.Tray.Host;
using Osmium.Tray.Host.Tray;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Tests;

/// <summary>Balloons are queued, never overwritten, and a click opens what the balloon on screen was about.</summary>
[Collection(TrayCollection.Name)]
public class NotifyIconFakeTests
{
    [Fact]
    public void TwoBalloonsInARowAreQueuedNotOverwritten()
    {
        var loop = new ManualTrayLoop();
        var icon = new RecordingTrayIcon();
        var queue = new BalloonQueue(icon, loop);
        queue.Enqueue(NotifyKind.Info, "First", "one", "a");
        queue.Enqueue(NotifyKind.Error, "Second", "two", "b");
        queue.Enqueue(NotifyKind.Warning, "Third", "three", "c");
        Assert.Equal(["First"], icon.Balloons.Select(b => b.Title));
        queue.Shown();
        queue.Gone(); // hidden
        Assert.Equal(["First", "Second"], icon.Balloons.Select(b => b.Title));
        loop.Advance(BalloonQueue.Patience - TimeSpan.FromSeconds(1));
        Assert.Equal(2, icon.Balloons.Count);
        loop.Advance(TimeSpan.FromSeconds(1)); // no hide, timeout or click in 10 s
        Assert.Equal(["First", "Second", "Third"], icon.Balloons.Select(b => b.Title));
        Assert.Equal(NotifyKind.Error, icon.Balloons[1].Kind);
    }

    [Fact]
    public void AClickMapsToTheTagOfTheBalloonShownLast()
    {
        var loop = new ManualTrayLoop();
        var queue = new BalloonQueue(new RecordingTrayIcon(), loop);
        queue.Enqueue(NotifyKind.Info, "First", "one", "job:1");
        Assert.Equal((false, (string?)null), queue.Clicked()); // not reported shown: no tag
        queue.Enqueue(NotifyKind.Info, "Second", "two", "job:2");
        queue.Enqueue(NotifyKind.Info, "Third", "three", "job:3");
        queue.Shown();
        Assert.Equal((true, "job:2"), queue.Clicked()); // the click sends the next
        queue.Shown();
        Assert.Equal((true, "job:3"), queue.Clicked());
    }

    [Fact]
    public void TitlesAndBodiesAreCutToWindowsLimits()
    {
        var icon = new RecordingTrayIcon();
        var queue = new BalloonQueue(icon, new ManualTrayLoop());
        queue.Enqueue(NotifyKind.Info, new string('t', 200), new string('b', 1000), null);
        Assert.Equal(TrayText.BalloonTitleMax, icon.Balloons[0].Title.Length);
        Assert.Equal(TrayText.BalloonBodyMax, icon.Balloons[0].Body.Length);
    }

    [Fact]
    public void AClickWithNoRecordedShowOpensTheMainWindow()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(window: window);
        rig.Host.Notify(NotifyKind.Info, "Done", "a.osa", TrayHost.JobsTag);
        rig.Events.OnBalloonClicked(); // Windows reported no show (quiet time)
        rig.Loop.Pump();
        Assert.Equal(["show: Compress"], window.Requests);

        rig.Host.Notify(NotifyKind.Warning, "Osmium is not lending this PC", "…", TrayHost.ClusterTag);
        rig.Events.OnBalloonShown();
        rig.Events.OnBalloonClicked();
        Assert.Equal("show: Cluster", window.Requests[^1]);
    }

    [Fact]
    public void TheIconOpensTheWindowAndItsMenuOnRightClick()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(window: window);
        Assert.Equal(0, TrayMessages.Dispatch(rig.Events, TrayMessages.IconCallback, PackPoint(10, 20), (nint)TrayMessages.NIN_SELECT, 0xC123));
        Assert.Equal(0, TrayMessages.Dispatch(rig.Events, TrayMessages.IconCallback, PackPoint(10, 20), (nint)TrayMessages.NIN_KEYSELECT, 0xC123));
        Assert.Equal(0, TrayMessages.Dispatch(rig.Events, TrayMessages.IconCallback, PackPoint(10, 20), (nint)TrayMessages.WM_LBUTTONDBLCLK, 0xC123));
        Assert.Equal(["show: Compress", "show: Compress", "show: Compress"], window.Requests);
        TrayMessages.Dispatch(rig.Events, TrayMessages.IconCallback, PackPoint(1900, 1050), (nint)TrayMessages.WM_CONTEXTMENU, 0xC123);
        Assert.Equal("menu", rig.Platform.Calls[^1]);
        Assert.Equal(rig.Host.TrayMenu.Items.Select(i => i.Text), rig.Platform.LastMenu!.Select(i => i.Text));
    }

    private static nuint PackPoint(int x, int y) => (nuint)(uint)((y << 16) | (x & 0xFFFF));
}
