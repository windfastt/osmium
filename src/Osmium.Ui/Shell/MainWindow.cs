using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Osmium.Desktop.Settings;
using Osmium.Ui.Host;
using Osmium.Ui.Pages;

namespace Osmium.Ui.Shell;

/// <summary>
/// The main window: the navigation rail on the left, the current page, and the status line. Pages are created on first
/// visit. Files dropped on the window go to the current page if it is an <see cref="IFileDropTarget"/>. Closing the
/// window disposes it with its pages (a reopen builds a new one), after asking when a page holds unsaved edits; jobs
/// never run in the window process, so closing it never stops one. UI thread only.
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

    private readonly Dictionary<string, Control> _pages = [];
    private readonly Dictionary<string, Button> _rail = [];
    private readonly ContentControl _host = new();
    private readonly TextBlock _status = new() { Classes = { "caption" }, Margin = new Thickness(16, 4) };
    private bool _closeConfirmed;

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

        var rail = new StackPanel { Width = 216, Spacing = 2, Margin = new Thickness(4, 12, 4, 4) };
        rail.Children.Add(new TextBlock { Text = "Osmium", FontSize = 19, FontWeight = FontWeight.Bold, Margin = new Thickness(12, 0, 0, 12) });
        foreach (var name in PageNames.All)
        {
            var b = new Button { Content = name, HorizontalAlignment = HorizontalAlignment.Stretch, Height = 36, Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
            AutomationProperties.SetName(b, name);
            b.Click += (_, _) => Navigate(name);
            _rail[name] = b;
            rail.Children.Add(b);
        }
        var root = new DockPanel();
        DockPanel.SetDock(_status, Dock.Bottom);
        DockPanel.SetDock(rail, Dock.Left);
        root.Children.Add(_status);
        root.Children.Add(rail);
        root.Children.Add(_host);
        Content = root;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        KeyDown += OnKeyDown;
        UpdateStatus();
        Navigate(PageNames.Compress);
    }

    /// <summary>The host link the pages use.</summary>
    public HostLink Host { get; }

    /// <summary>The page shown now.</summary>
    public string CurrentPage { get; private set; } = PageNames.Compress;

    public CompressPage CompressPage => Page<CompressPage>(PageNames.Compress);
    public ArchivesPage ArchivesPage => Page<ArchivesPage>(PageNames.Archives);

    /// <summary>The page called <paramref name="name"/>, created when first asked for.</summary>
    public T Page<T>(string name) where T : Control => (T)GetPage(name);

    private Control GetPage(string name)
    {
        if (!_pages.TryGetValue(name, out var page)) _pages[name] = page = Factories[name](Host);
        return page;
    }

    /// <summary>Shows <paramref name="page"/>; an unknown or hidden name shows Compress.</summary>
    public void Navigate(string page)
    {
        if (!Factories.ContainsKey(page) || !_rail[page].IsVisible) page = PageNames.Compress;
        CurrentPage = page;
        var control = GetPage(page);
        _host.Content = control;
        foreach (var (name, b) in _rail) b.FontWeight = name == page ? FontWeight.SemiBold : FontWeight.Normal;
        if (control is IPage p) p.Activated();
    }

    /// <summary>Shows or hides a page's rail item (the Advanced switch hides Lab, Rules and Cluster).</summary>
    public void SetPageVisible(string page, bool visible)
    {
        _rail[page].IsVisible = visible;
        if (!visible && CurrentPage == page) Navigate(PageNames.Compress);
    }

    /// <summary>The names, in navigation order, of the created pages that hold unsaved edits.</summary>
    public IReadOnlyList<string> PagesWithUnsavedChanges() =>
        PageNames.All.Where(n => _pages.TryGetValue(n, out var p) && p is IUnsavedChanges { HasUnsavedChanges: true }).ToList();

    private void UpdateStatus() => _status.Text = string.Join(" · ", Host.Status);

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.Key < Key.D1 || e.Key > Key.D8) return;
        Navigate(PageNames.All[e.Key - Key.D1]);
        e.Handled = true;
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

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed) return;
        var unsaved = PagesWithUnsavedChanges();
        if (unsaved.Count > 0)
        {
            e.Cancel = true;
            string names = unsaved.Count == 1 ? unsaved[0] : string.Join(", ", unsaved.Take(unsaved.Count - 1)) + " and " + unsaved[^1];
            if (!await Ui.AskAsync($"{names} {(unsaved.Count == 1 ? "has" : "have")} changes that are not saved. Closing the window discards them.",
                    "Discard changes", "Keep editing", "Osmium", yesIsDefault: false))
                return;
            _closeConfirmed = true;
            Close();
            return;
        }
        if (Host.Settings.Current.General.CloseButton == CloseAction.Exit && Host.Connected)
        {
            e.Cancel = true;
            Host.ExitApp(confirm: true);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _pages.Clear();
        _host.Content = null;
        GC.Collect();
    }
}
