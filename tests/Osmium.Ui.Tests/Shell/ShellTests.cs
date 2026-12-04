using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Osmium.Desktop.Link;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Tests.Shell;

/// <summary>A page for the shell's tests: it can hold edits and take dropped files.</summary>
internal sealed class FakePage : UserControl, IUnsavedChanges, IFileDropTarget
{
    public bool HasUnsavedChanges { get; set; }
    public List<string> Dropped { get; } = [];
    public bool CanDrop(IReadOnlyList<string> paths) => true;
    public void Drop(IReadOnlyList<string> paths) => Dropped.AddRange(paths);
}

[Collection(nameof(ShellTests))]
[CollectionDefinition(nameof(ShellTests), DisableParallelization = true)]
public class ShellTests
{
    private static MainWindow Open(double width = 1040, double height = 760, HostLink? host = null)
    {
        var w = new MainWindow(host ?? HostLink.Offline()) { Width = width, Height = height };
        w.Show();
        Dispatcher.UIThread.RunJobs();
        return w;
    }

    [Fact]
    public Task TheRailIsCompactBelow1000Dips() => Headless.Run(() =>
    {
        var w = Open(1040);
        Assert.False(w.RailCompact);
        w.Width = 900;
        Dispatcher.UIThread.RunJobs();
        Assert.True(w.RailCompact);
        Assert.All(w.RailItems, kv => Assert.Equal(kv.Key, ToolTip.GetTip(kv.Value)));
        w.Close();
    });

    [Fact]
    public Task TheRailAndTheShortcutsNavigateAndNameTheirState() => Headless.Run(() =>
    {
        var w = Open();
        ((ListBox)w.RailItems[PageNames.Archives].Parent!).SelectedItem = w.RailItems[PageNames.Archives];
        Assert.Equal(PageNames.Archives, w.CurrentPage);
        w.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.D8, KeyModifiers = KeyModifiers.Control });
        Assert.Equal(PageNames.Log, w.CurrentPage);
        Assert.True(w.RailItems[PageNames.Log].IsSelected);
        Assert.False(w.RailItems[PageNames.Archives].IsSelected);
        var peer = ControlAutomationPeer.CreatePeerForElement(w.RailItems[PageNames.Log]);
        Assert.Equal(PageNames.Log, peer.GetName());
        Assert.True(peer.GetProvider<ISelectionItemProvider>()!.IsSelected);
        w.SetPageVisible(PageNames.Lab, false);
        w.Navigate(PageNames.Lab);
        Assert.Equal(PageNames.Compress, w.CurrentPage);
        w.Close();
    });

    [Fact]
    public Task PagesAreCreatedOnFirstVisit() => Headless.Run(() =>
    {
        var w = Open();
        Assert.Equal([PageNames.Compress], w.CreatedPages.Keys);
        w.Navigate(PageNames.Jobs);
        Assert.Equal(2, w.CreatedPages.Count);
        w.Close();
    });

    [Fact]
    public Task DroppedFilesGoToTheCurrentPage() => Headless.Run(() =>
    {
        var fake = new FakePage();
        MainWindow.PageFactoryOverride = (name, _) => name == PageNames.Archives ? fake : null;
        try
        {
            var w = Open();
            Assert.False(w.RouteDrop(["/tmp/a.osa"]));
            w.Navigate(PageNames.Archives);
            Assert.True(w.RouteDrop(["/tmp/a.osa"]));
            Assert.Equal(["/tmp/a.osa"], fake.Dropped);
            w.Close();
        }
        finally { MainWindow.PageFactoryOverride = null; }
    });

    [Fact]
    public Task UnsavedEditsAreAskedAboutAndKeepEditingKeepsTheWindow() => Headless.Run(() =>
    {
        var settings = new FakePage { HasUnsavedChanges = true };
        var rules = new FakePage { HasUnsavedChanges = true };
        MainWindow.PageFactoryOverride = (name, _) => name switch { PageNames.Settings => settings, PageNames.Rules => rules, _ => null };
        var asked = new List<string>();
        var before = Ui.Unattended;
        Ui.Unattended = asked.Add;
        try
        {
            var w = Open();
            w.Navigate(PageNames.Settings);
            w.Navigate(PageNames.Rules);
            Assert.Equal([PageNames.Rules, PageNames.Settings], w.PagesWithUnsavedChanges());
            w.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.True(w.IsVisible, "Keep editing (the unattended answer) keeps the window");
            Assert.Equal(["Rules and Settings have changes that are not saved. Closing the window discards them."], asked);
            settings.HasUnsavedChanges = rules.HasUnsavedChanges = false;
            w.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(w.IsVisible);
        }
        finally { MainWindow.PageFactoryOverride = null; Ui.Unattended = before; }
    });

    [Fact]
    public Task AClosedWindowAndItsPagesAreCollected() => Headless.Run(() =>
    {
        WeakReference Make()
        {
            var w = Open();
            foreach (var p in PageNames.All) w.Navigate(p);
            var weak = new WeakReference(w.CreatedPages[PageNames.Jobs]);
            w.Close();
            Dispatcher.UIThread.RunJobs();
            return weak;
        }
        var page = Make();
        for (int i = 0; i < 5 && page.IsAlive; i++)
        {
            Dispatcher.UIThread.RunJobs();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(page.IsAlive);
    });

    [Fact]
    public Task TheDisconnectedBannerIsAnnouncedWhenTheTrayStops() => Headless.Run(async () =>
    {
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        var host = HostLink.Connect(window);
        var w = Open(host: host);
        Assert.False(w.DisconnectedBanner.IsVisible);
        await tray.DisposeAsync();
        for (int i = 0; i < 50 && !host.Disconnected; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
        Dispatcher.UIThread.RunJobs();
        Assert.True(host.Disconnected);
        Assert.True(w.DisconnectedBanner.IsVisible);
        Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(w.DisconnectedBanner));
        w.Close();
    });

    [Fact]
    public Task TheShellRendersInHighContrastAndAtDoubleScaling() => Headless.Run(() =>
    {
        foreach (var page in PageNames.All)
        {
            var hc = new MainWindow(HostLink.Offline()) { Width = 1040, Height = 760, RequestedThemeVariant = Render.Variant("hc") };
            Render.Show(hc);
            hc.Navigate(page);
            Dispatcher.UIThread.RunJobs();
            if (page == PageNames.Compress) Render.Shoot(hc, "shell-rail");
            Render.AssertHighContrast(hc);
            hc.Close();
        }
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var w = Render.Show(new MainWindow(HostLink.Offline()) { Width = 1040, Height = 760, RequestedThemeVariant = theme }, 2.0);
            Render.Shoot(w, "shell-rail");
            var findings = Osmium.Ui.Controls.LayoutAudit.Run(w);
            Assert.True(findings.Count == 0, string.Join("\n", findings));
            w.Close();
        }
    });

    [Fact]
    public Task TheShellRendersAtBothSizesInBothThemes() => Headless.Run(() =>
    {
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            foreach (var (w, h, id) in new[] { (1040, 760, "shell-rail"), (900, 600, "shell-rail-compact") })
            {
                var win = new MainWindow(HostLink.Offline()) { Width = w, Height = h, RequestedThemeVariant = theme };
                win.Show();
                Render.Shoot(win, id);
                var findings = Osmium.Ui.Controls.LayoutAudit.Run(win);
                Assert.True(findings.Count == 0, string.Join("\n", findings));
                win.Close();
            }
    });
}
