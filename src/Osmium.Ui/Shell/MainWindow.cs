using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Theming;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Pages;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Shell;

/// <summary>
/// The main window: the navigation rail on the left (compact, icons only, below 1000 DIPs of client width), the current
/// page, and the status line. Pages are created on first visit. Files dropped on the window go to the current page if it
/// is an <see cref="IFileDropTarget"/>. While the tray process is not running, a banner says so (a live region) and the
/// pages disable what needs it. Closing the window disposes it with its pages (a reopen builds a new one), after asking
/// when a page holds unsaved edits; jobs never run in the window process, so closing it never stops one. UI thread only.
/// </summary>
public sealed class MainWindow : Window
{
    private static readonly Dictionary<string, Func<HostLink, Control>> Factories = new()
    {
        [PageNames.Compress] = h => new CompressPage(h),
        [PageNames.Jobs] = h => new JobsPage(h),
        [PageNames.Archives] = h => new ArchivesPage(h),
        [PageNames.Lab] = h => new LabPage(h),
        [PageNames.Rules] = h => new RulesPage(h),
        [PageNames.Cluster] = h => new ClusterPage(h),
        [PageNames.Settings] = h => new SettingsPage(h),
        [PageNames.Log] = h => new LogPage(h),
    };

    private static readonly Dictionary<string, string> Glyphs = new()
    {
        [PageNames.Compress] = "Compress", [PageNames.Jobs] = "Jobs", [PageNames.Archives] = "Archive", [PageNames.Lab] = "Lab",
        [PageNames.Rules] = "Rules", [PageNames.Cluster] = "Cluster", [PageNames.Settings] = "Settings", [PageNames.Log] = "Log",
    };

    private readonly Dictionary<string, Control> _pages = [];
    private readonly Dictionary<string, ListBoxItem> _items = [];
    private readonly ListBox _top = new() { Classes = { "rail" } };
    private readonly ListBox _bottom = new() { Classes = { "rail" } };
    private readonly Border _rail = new() { BorderThickness = new Thickness(0, 0, 1, 0) };
    private readonly TextBlock _brand = new() { Text = "Osmium", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly ContentControl _host = new();
    private readonly Banner _disconnected = new()
    {
        Kind = BannerKind.Error, Live = true, IsVisible = false, ActionText = "Start Osmium", Margin = new Thickness(24, 16, 24, 0),
        Text = "Osmium stopped running in the notification area. Jobs, settings and Explorer commands wait until it runs again.",
    };
    private readonly TextBlock _status = new() { Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _closeConfirmed, _navigating;

    public MainWindow() : this(HostLink.Offline()) { }

    public MainWindow(HostLink host)
    {
        Host = host;
        Title = "Osmium";
        Icon = host.AppIcon;
        Width = 1040;
        Height = 760;
        MinWidth = 900;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        foreach (var name in PageNames.All)
        {
            var item = new ListBoxItem { Content = RailContent(name), Tag = name };
            AutomationProperties.SetName(item, name);
            ToolTip.SetTip(item, name);
            _items[name] = item;
            (RailLayout.BottomGroup.Contains(name) ? _bottom : _top).Items.Add(item);
        }
        AutomationProperties.SetName(_top, "Pages");
        AutomationProperties.SetName(_bottom, "Settings and log");
        _top.SelectionChanged += (_, _) => OnRailSelection(_top, _bottom);
        _bottom.SelectionChanged += (_, _) => OnRailSelection(_bottom, _top);

        var logo = new Image { Width = 24, Height = 24, Source = LoadLogo() };
        _brand.Classes.Add("brand");
        var brandRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 16, 12, 16), Children = { logo, _brand } };
        var divider = new Border { Height = 1, Margin = new Thickness(12, 8) };
        divider.Bind(Border.BackgroundProperty, this.GetResourceObservable(Tokens.LineSoft));
        var bottomGroup = new StackPanel { Children = { divider, _bottom }, Margin = new Thickness(0, 0, 0, 8) };
        var railPanel = new DockPanel();
        DockPanel.SetDock(brandRow, Dock.Top);
        DockPanel.SetDock(bottomGroup, Dock.Bottom);
        railPanel.Children.AddRange([brandRow, bottomGroup, _top]);
        _rail.Child = railPanel;
        _rail.Width = RailLayout.Width;
        _rail.Bind(Border.BorderBrushProperty, this.GetResourceObservable(Tokens.LineSoft));

        var statusLine = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Height = 28, Padding = new Thickness(16, 0), Child = _status };
        statusLine.Bind(Border.BorderBrushProperty, this.GetResourceObservable(Tokens.LineSoft));

        var pageArea = new DockPanel();
        DockPanel.SetDock(_disconnected, Dock.Top);
        pageArea.Children.AddRange([_disconnected, _host]);

        var root = new DockPanel();
        DockPanel.SetDock(statusLine, Dock.Bottom);
        DockPanel.SetDock(_rail, Dock.Left);
        root.Children.AddRange([statusLine, _rail, pageArea]);
        Content = root;

        _disconnected.ActionClick += (_, _) => StartOsmium?.Invoke();
        host.ConnectionChanged += UpdateConnection;
        UpdateConnection();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        KeyDown += OnKeyDown;
        _statusTimer.Tick += (_, _) => UpdateStatus();
        UpdateStatus();
        Navigate(PageNames.Compress);
    }

    /// <summary>The host link the pages use.</summary>
    public HostLink Host { get; }

    /// <summary>Tests: makes a page instead of the real one (null: the real page).</summary>
    internal static Func<string, HostLink, Control?>? PageFactoryOverride { get; set; }

    /// <summary>Starts Osmium's tray process (the disconnected banner's action); set by the window process.</summary>
    public static Action? StartOsmium { get; set; }

    /// <summary>The page shown now.</summary>
    public string CurrentPage { get; private set; } = PageNames.Compress;

    /// <summary>Whether the rail shows icons only (the client width is below 1000 DIPs).</summary>
    public bool RailCompact { get; private set; }

    /// <summary>The disconnected banner (shown while the tray process does not run).</summary>
    internal Banner DisconnectedBanner => _disconnected;

    /// <summary>The rail's items by page name (tests and the automation checks).</summary>
    internal IReadOnlyDictionary<string, ListBoxItem> RailItems => _items;

    /// <summary>The pages created so far.</summary>
    internal IReadOnlyDictionary<string, Control> CreatedPages => _pages;

    public CompressPage CompressPage => Page<CompressPage>(PageNames.Compress);
    public ArchivesPage ArchivesPage => Page<ArchivesPage>(PageNames.Archives);

    /// <summary>The page called <paramref name="name"/>, created when first asked for.</summary>
    public T Page<T>(string name) where T : Control => (T)GetPage(name);

    private Control GetPage(string name)
    {
        if (!_pages.TryGetValue(name, out var page))
            _pages[name] = page = PageFactoryOverride?.Invoke(name, Host) ?? Factories[name](Host);
        return page;
    }

    private static Bitmap? LoadLogo()
    {
        try
        {
            using var s = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Osmium.Window/Assets/osmium.ico"));
            return Bitmap.DecodeToWidth(s, 48);
        }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException)
        {
            Desktop.Link.AppLog.Warn("The rail's icon could not be loaded: " + e.Message);
            return null;
        }
    }

    private static Control RailContent(string name)
    {
        var icon = new Controls.Icon { Kind = Glyphs[name], Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Classes = { "label" } };
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, text } };
    }

    /// <summary>Shows <paramref name="page"/>; an unknown or hidden name shows Compress.</summary>
    public void Navigate(string page)
    {
        if (!Factories.ContainsKey(page) || !_items[page].IsVisible) page = PageNames.Compress;
        CurrentPage = page;
        var control = GetPage(page);
        _host.Content = control;
        _navigating = true;
        try
        {
            var item = _items[page];
            var (own, other) = RailLayout.BottomGroup.Contains(page) ? (_bottom, _top) : (_top, _bottom);
            own.SelectedItem = item;
            other.SelectedItem = null;
        }
        finally { _navigating = false; }
        if (control is IPage p) p.Activated();
    }

    private void OnRailSelection(ListBox list, ListBox other)
    {
        if (_navigating || list.SelectedItem is not ListBoxItem { Tag: string page }) return;
        Navigate(page);
    }

    /// <summary>Shows or hides a page's rail item (the Advanced switch hides Lab, Rules and Cluster).</summary>
    public void SetPageVisible(string page, bool visible)
    {
        _items[page].IsVisible = visible;
        if (!visible && CurrentPage == page) Navigate(PageNames.Compress);
    }

    /// <summary>The names, in navigation order, of the created pages that hold unsaved edits.</summary>
    public IReadOnlyList<string> PagesWithUnsavedChanges() =>
        PageNames.All.Where(n => _pages.TryGetValue(n, out var p) && p is IUnsavedChanges { HasUnsavedChanges: true }).ToList();

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        SetCompact(RailLayout.IsCompact(e.NewSize.Width));
    }

    private void SetCompact(bool compact)
    {
        if (compact == RailCompact) return;
        RailCompact = compact;
        _rail.Width = compact ? RailLayout.CompactWidth : RailLayout.Width;
        _brand.IsVisible = !compact;
        foreach (var list in new[] { _top, _bottom }) list.Classes.Set("compact", compact);
        foreach (var item in _items.Values)
            if (item.Content is StackPanel { Children: [_, TextBlock text] } panel)
            {
                text.IsVisible = !compact;
                panel.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            }
    }

    private void UpdateConnection()
    {
        _disconnected.IsVisible = Host.Disconnected;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _statusTimer.Start();
    }

    private void UpdateStatus() => _status.Text = string.Join(" · ", Host.Status);

    /// <summary>Ctrl+1 to Ctrl+8 (top-row digits or the numeric keypad) open the pages in rail order, Ctrl+, opens
    /// Settings, and Ctrl+Q exits Osmium (asking first while jobs run or a page holds unsaved edits).</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (ShortcutFor(e.Key, e.KeyModifiers) is not { } action) return;
        e.Handled = true;
        if (action == ExitShortcut)
        {
            if (Host.Connected) Host.ExitApp(confirm: true);
            else Close(); // no tray process: closing the window ends this process
        }
        else Navigate(action);
    }

    /// <summary>What <see cref="ShortcutFor"/> returns for Ctrl+Q.</summary>
    internal const string ExitShortcut = "exit";

    /// <summary>The page a key opens, <see cref="ExitShortcut"/> for Ctrl+Q, or null when the key is no shortcut.</summary>
    internal static string? ShortcutFor(Key key, KeyModifiers modifiers)
    {
        if (modifiers != KeyModifiers.Control) return null;
        int digit = key is >= Key.D1 and <= Key.D8 ? key - Key.D1 + 1 : key is >= Key.NumPad1 and <= Key.NumPad8 ? key - Key.NumPad1 + 1 : 0;
        if (digit > 0) return RailLayout.PageForShortcut(digit);
        return key switch
        {
            Key.OemComma => PageNames.Settings,
            Key.Q => ExitShortcut,
            _ => null,
        };
    }

    private static IReadOnlyList<string> PathsOf(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var paths = PathsOf(e);
        e.DragEffects = paths.Count > 0 && _host.Content is IFileDropTarget t && t.CanDrop(paths) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var paths = PathsOf(e);
        if (paths.Count > 0 && _host.Content is IFileDropTarget t && t.CanDrop(paths)) t.Drop(paths);
    }

    /// <summary>Routes dropped paths to the current page (the drop handler and the tests).</summary>
    internal bool RouteDrop(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || _host.Content is not IFileDropTarget t || !t.CanDrop(paths)) return false;
        t.Drop(paths);
        return true;
    }

    /// <summary>Closes the window without asking about unsaved edits, which are discarded (the self-test's close and
    /// reopen cycles).</summary>
    internal void CloseDiscarding()
    {
        _closeConfirmed = true;
        Close();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed) return;
        var unsaved = PagesWithUnsavedChanges();
        bool exits = Host.Connected && Host.Settings.Current.General.CloseButton == CloseAction.Exit;
        // When the close exits Osmium, the tray's exit question names the running work; otherwise this one does.
        IReadOnlyList<string> stopping = exits && unsaved.Count == 0 ? [] : OperationsStoppedByClosing();
        if (unsaved.Count > 0 || stopping.Count > 0)
        {
            e.Cancel = true;
            bool edits = unsaved.Count > 0;
            if (!await Ui.AskAsync(CloseQuestion(unsaved, stopping), edits ? "Discard changes" : "Stop and close",
                    edits ? "Keep editing" : "Keep running", "Osmium", yesIsDefault: false))
                return;
            _closeConfirmed = true;
            Close();
            return;
        }
        if (Host.Connected && Host.Settings.Current.General.CloseButton == CloseAction.Exit)
        {
            e.Cancel = true;
            Host.ExitApp(confirm: true);
        }
    }

    /// <summary>The names of the work on the created pages that closing the window stops ("The Lab run").</summary>
    public IReadOnlyList<string> OperationsStoppedByClosing() =>
        PageNames.All.Select(n => _pages.TryGetValue(n, out var p) && p is IStopsOnClose s ? s.RunningOperation : null).OfType<string>().ToList();

    /// <summary>The closing question: the work that closing stops, then the pages whose edits it discards.</summary>
    internal static string CloseQuestion(IReadOnlyList<string> unsavedPages, IReadOnlyList<string> operations)
    {
        var lines = new List<string>();
        if (operations.Count > 0)
            lines.Add(operations.Count == 1 ? $"{operations[0]} is still running. Closing the window stops it."
                : $"{string.Join(", ", operations.Take(operations.Count - 1))} and {operations[^1]} are still running. Closing the window stops them.");
        if (unsavedPages.Count > 0) lines.Add(UnsavedQuestion(unsavedPages));
        return string.Join("\n", lines);
    }

    /// <summary>"Settings and Rules have changes that are not saved. Closing the window discards them."</summary>
    internal static string UnsavedQuestion(IReadOnlyList<string> pages)
    {
        string names = pages.Count == 1 ? pages[0] : string.Join(", ", pages.Take(pages.Count - 1)) + " and " + pages[^1];
        return $"{names} {(pages.Count == 1 ? "has" : "have")} changes that are not saved. Closing the window discards them.";
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _statusTimer.Stop();
        Host.ConnectionChanged -= UpdateConnection;
        _pages.Clear();
        _host.Content = null;
        Content = null;
        GC.Collect();
    }
}
