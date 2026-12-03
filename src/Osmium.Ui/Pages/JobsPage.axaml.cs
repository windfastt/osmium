using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Osmium.Core.Text;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Text;
using Osmium.Desktop.Tray;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Pages;

/// <summary>
/// The Jobs page: the unfinished Extract here folders (one banner each), the running job with a meter, every job in a
/// list with its state as a dot and a word and its progress as a bar, and for the selected job what it did (tiles,
/// the outcome in words, what it left out) and its log. Everything comes from the tray's job snapshots; every command
/// goes back through the host. Every member here is part of what the shell, the host and the self-test call; each
/// completes once the page shows the result.
/// </summary>
public partial class JobsPage : UserControl, IPage
{
    public const string Lede = "Queued, running and finished jobs. Jobs run one at a time; each uses all configured threads.";

    private readonly IJobsView _jobs;
    private readonly PageHeader _header = new() { Title = "Jobs", Lede = Lede };
    private readonly StackPanel _banners = new() { Spacing = 8, Name = "Unfinished" };
    private readonly OsmiumList _list = new() { ListName = "Jobs" };
    private readonly Card _running = new() { Header = "Running now", Name = "RunningNow", Margin = new Thickness(0, 0, 0, 16), IsVisible = false };
    private readonly TextBlock _runName = new() { Classes = { "strong", "user" }, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly Tag _runKind = new() { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Tag _runPaused = new() { Text = "Paused", Kind = TagKind.Warning, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Meter _meter = new() { Name = "RunningMeter" };
    private readonly TextBlock _runLine = new() { Classes = { "body" }, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _runPercent = new() { Classes = { "strong", "num" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    private readonly Button _runPause = new() { Content = "Pause" }, _runCancel = new() { Content = "Cancel" };
    private readonly Card _result = new() { Name = "Result", IsVisible = false };
    private readonly Card _logCard = new() { Header = "Job log", Name = "JobLog", IsVisible = false, Margin = new Thickness(16, 0, 0, 0) };
    private readonly TextBlock _log = new() { Classes = { "mono" }, TextWrapping = TextWrapping.Wrap, Name = "Log" };
    private readonly Button _pause = new() { Content = "Pause" }, _resume = new() { Content = "Resume" }, _cancel = new() { Content = "Cancel" },
        _showOutput = new() { Content = "Show output" }, _clearFinished = new() { Content = "Clear finished" };
    private readonly Grid _details = new() { ColumnDefinitions = new ColumnDefinitions("*,*"), Margin = new Thickness(0, 16, 0, 0), MaxHeight = 280 };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private Guid? _selected, _logOf;
    private string _fullLog = "";
    private bool _wide;

    public JobsPage() : this(HostLink.Offline()) { }

    public JobsPage(HostLink host) : this(host, host.Jobs) { }

    /// <summary>A page that shows <paramref name="jobs"/> (the self-test's empty page).</summary>
    internal JobsPage(HostLink host, IJobsView jobs)
    {
        Host = host;
        _jobs = jobs;
        InitializeComponent();

        _pause.Click += (_, _) => Each(_jobs.Pause);
        _resume.Click += (_, _) => Each(_jobs.Resume);
        _cancel.Click += (_, _) => Each(_jobs.Cancel);
        _showOutput.Click += (_, _) => { if (Selected()?.Output is { Length: > 0 } o) Reveal(o); };
        _clearFinished.Click += (_, _) => _jobs.ClearFinished();
        var toolbar = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Margin = new Thickness(0, 16, 0, 16), Children = { _pause, _resume, _cancel, _showOutput, _clearFinished } };

        // Running now.
        _runPause.Click += (_, _) => { if (RunningJob() is { } j) { if (j.State == JobState.Paused) _jobs.Resume(j.Id); else _jobs.Pause(j.Id); } };
        _runCancel.Click += (_, _) => { if (RunningJob() is { } j) _jobs.Cancel(j.Id); };
        var nameRow = new DockPanel { Children = { _runPaused, _runKind, _runName } };
        DockPanel.SetDock(_runKind, Dock.Right);
        DockPanel.SetDock(_runPaused, Dock.Right);
        var meterRow = new DockPanel { Children = { _runPercent, _meter } };
        DockPanel.SetDock(_runPercent, Dock.Right);
        _meter.VerticalAlignment = VerticalAlignment.Center;
        _running.HeaderContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _runPause, _runCancel } };
        _running.Content = new StackPanel { Spacing = 8, Children = { nameRow, meterRow, _runLine } };

        // The list.
        _list.Columns = Columns(false);
        _list.SelectionMode = SelectionMode.Multiple;
        _list.EmptyState = new EmptyState
        {
            Glyph = "Jobs", Title = "No jobs yet", ActionText = "Go to Compress",
            Hint = "Compression, extraction and test jobs appear here with live progress. Drop files on the Compress page to start one.",
        };
        _list.EmptyState.ActionClick += (_, _) => Host.Main?.Navigate(PageNames.Compress);
        _list.SelectionChanged += (_, _) =>
        {
            _selected = (_list.SelectedItem as JobSnapshot)?.Id;
            ShowSelected();
            UpdateButtons();
        };
        var listCard = new Card { Content = _list, Padding = new Thickness(0), Name = "ListCard" };

        // The selected job: result and log side by side.
        var copy = new Button { Content = "Copy" };
        copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } c) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(c, _fullLog); };
        _logCard.HeaderContent = copy;
        // Long lines wrap (Copy takes the whole text); only the height scrolls.
        var logScroll = new ScrollViewer { Content = _log, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var logBox = new Border { Child = logScroll, Padding = new Thickness(8), CornerRadius = new CornerRadius(6) };
        logBox.Bind(Border.BackgroundProperty, this.GetResourceObservable(Tokens.Code));
        _logCard.Content = logBox;
        Grid.SetColumn(_logCard, 1);
        _details.Children.Add(_result);
        _details.Children.Add(_logCard);
        _details.IsVisible = false;

        var root = new DockPanel { Children = { _header, toolbar, _banners, _running, _details, listCard } };
        DockPanel.SetDock(_header, Dock.Top);
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(_banners, Dock.Top);
        DockPanel.SetDock(_running, Dock.Top);
        DockPanel.SetDock(_details, Dock.Bottom);
        root.Bind(MarginProperty, this.GetResourceObservable("PagePadding"));
        Content = root;

        _timer.Tick += (_, _) => { if (IsEffectivelyVisible) UpdateRunning(); else _timer.Stop(); };
        SizeChanged += (_, e) => SetWide(e.NewSize.Width >= 1000);
        Refresh();
        RefreshBanners();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>The list control (tests).</summary>
    internal OsmiumList List => _list;
    internal Card RunningCard => _running;
    internal Card ResultCard => _result;
    internal Meter RunningMeter => _meter;

    /// <summary>Every job, newest first: this session's in the order they were queued, then the history.</summary>
    private List<JobSnapshot> All() =>
        _jobs.Snapshots.Concat(_jobs.History.Where(h => _jobs.Snapshots.All(s => s.Id != h.Id)))
            .OrderByDescending(j => j.Sequence).ThenByDescending(j => j.Created).ToList();

    private JobSnapshot? RunningJob() => _jobs.Snapshots.FirstOrDefault(j => j.State is JobState.Running or JobState.Paused);

    private JobSnapshot? Selected() => _selected is { } id ? All().FirstOrDefault(j => j.Id == id) : null;

    private void Each(Action<Guid> act)
    {
        foreach (var j in _list.SelectedItems.OfType<JobSnapshot>()) act(j.Id);
    }

    private void SetWide(bool wide)
    {
        if (wide == _wide) return;
        _wide = wide;
        _list.Columns = Columns(wide);
    }

    private static IReadOnlyList<OsmiumListColumn> Columns(bool wide)
    {
        var name = new OsmiumListColumn<JobSnapshot>("Name", j => DisplayText.Escape(j.Name), (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase), ColumnClass.Flex);
        var kind = new OsmiumListColumn<JobSnapshot>("Kind", j => j.Kind.ToString(), (a, b) => a.Kind.CompareTo(b.Kind), ColumnClass.Text, 84);
        var state = new OsmiumListColumn<JobSnapshot>("State", j => JobProgressText.State(j).Word, (a, b) => a.State.CompareTo(b.State), ColumnClass.Text, 112, StateCell);
        var progress = new OsmiumListColumn<JobSnapshot>("Progress", ProgressWords, null, ColumnClass.Text, 232, ProgressCell);
        var input = new OsmiumListColumn<JobSnapshot>("Input", j => j.BytesIn > 0 ? TrayText.Bytes(j.BytesIn) : "", (a, b) => a.BytesIn.CompareTo(b.BytesIn), ColumnClass.Number, 84);
        var output = new OsmiumListColumn<JobSnapshot>("Output", j => j.BytesOut > 0 ? TrayText.Bytes(j.BytesOut) : "", (a, b) => a.BytesOut.CompareTo(b.BytesOut), ColumnClass.Number, 84);
        var ratio = new OsmiumListColumn<JobSnapshot>("Ratio", j => j.Kind == JobKind.Compress && j.BytesIn > 0 && j.BytesOut > 0 ? j.Ratio.ToString("P1", CultureInfo.CurrentCulture) : "", (a, b) => a.Ratio.CompareTo(b.Ratio), ColumnClass.Number, 72);
        var elapsed = new OsmiumListColumn<JobSnapshot>("Elapsed", j => j.State == JobState.Queued ? "" : TrayText.Duration(j.Elapsed), (a, b) => a.Elapsed.CompareTo(b.Elapsed), ColumnClass.Number, 80);
        var eta = new OsmiumListColumn<JobSnapshot>("ETA", j => j.Eta is { } e ? TrayText.Duration(e) : "", null, ColumnClass.Number, 72);
        return wide ? [name, kind, state, progress, input, output, ratio, elapsed, eta] : [name, state, progress, elapsed];
    }

    private static string ProgressWords(JobSnapshot j) =>
        j.State is JobState.Running or JobState.Paused
            ? (j.BytesTotal == 0 && j.BytesIn > 0 ? TrayText.Bytes(j.BytesIn) + " read" : Math.Clamp(j.Fraction, 0, 1).ToString("P0", CultureInfo.CurrentCulture))
            : j.State == JobState.Queued ? "Queued" : TrayText.FinishedStatus(j);

    /// <summary>An 8-DIP dot in the state's colour and the word (the word carries the meaning).</summary>
    private static Control StateCell(JobSnapshot j)
    {
        var (word, kind) = JobProgressText.State(j);
        var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
        dot.Bind(Border.BackgroundProperty, dot.GetResourceObservable(kind switch
        {
            JobStateKind.Live => Tokens.Live,
            JobStateKind.Warning => Tokens.Warning,
            JobStateKind.Success => Tokens.Success,
            JobStateKind.Danger => Tokens.Danger,
            _ => Tokens.Muted,
        }));
        var text = new TextBlock { Text = word, VerticalAlignment = VerticalAlignment.Center };
        var cell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 0), Children = { dot, text } };
        AutomationProperties.SetName(cell, word);
        return cell;
    }

    /// <summary>Running and paused jobs: a 6-DIP bar and the percentage ("32 MB read" with no bar when the total is
    /// unknown); finished jobs: how they ended, in Danger for a failure.</summary>
    private static Control ProgressCell(JobSnapshot j)
    {
        string words = ProgressWords(j);
        Control cell;
        if (j.State is JobState.Running or JobState.Paused && !(j.BytesTotal == 0 && j.BytesIn > 0))
        {
            var bar = new Meter { Height = 6, Width = 120, Value = Math.Clamp(j.Fraction, 0, 1), State = j.State == JobState.Paused ? MeterState.Paused : MeterState.Normal, VerticalAlignment = VerticalAlignment.Center };
            var text = new TextBlock { Text = words, Classes = { "num" }, VerticalAlignment = VerticalAlignment.Center };
            cell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { bar, text } };
        }
        else
        {
            var text = new TextBlock { Text = words, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            if (j.State == JobState.Failed) text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(Tokens.Danger));
            ToolTip.SetTip(text, words);
            cell = text;
        }
        cell.Margin = new Thickness(8, 0);
        AutomationProperties.SetName(cell, (j.State is JobState.Running or JobState.Paused ? JobProgressText.State(j).Word + ", " : "") + words);
        return cell;
    }

    // ------------------------------------------------------------------ updates

    private void Refresh()
    {
        var all = All();
        var keep = _selected;
        _list.ItemsSource = all;
        if (keep is { } id && all.FirstOrDefault(j => j.Id == id) is { } again) _list.SelectedItem = again;
        int running = _jobs.Snapshots.Count(j => j.State is JobState.Running or JobState.Paused), queued = _jobs.Snapshots.Count(j => j.State == JobState.Queued);
        int finished = all.Count(j => !j.IsActive);
        _header.Spec = $"Jobs · {running} running · {queued} queued · {finished} finished";
        UpdateRunning();
        ShowSelected();
        UpdateButtons();
    }

    private void UpdateRunning()
    {
        var j = RunningJob();
        _running.IsVisible = j is not null;
        if (j is null) { _timer.Stop(); return; }
        if (!_timer.IsEnabled && IsEffectivelyVisible) _timer.Start();
        _runName.Text = DisplayText.Escape(j.Name);
        ToolTip.SetTip(_runName, _runName.Text);
        _runKind.Text = j.Kind.ToString();
        _runPaused.IsVisible = j.State == JobState.Paused;
        bool unknown = JobProgressText.IsIndeterminate(j);
        _meter.Value = unknown ? null : Math.Clamp(j.Fraction, 0, 1);
        _meter.State = j.State == JobState.Paused ? MeterState.Paused : MeterState.Normal;
        _runLine.Text = JobProgressText.Line(j, CultureInfo.CurrentCulture);
        _runPercent.Text = Math.Clamp(j.Fraction, 0, 1).ToString("P0", CultureInfo.CurrentCulture);
        _runPercent.IsVisible = !unknown;
        _runPause.Content = j.State == JobState.Paused ? "Resume" : "Pause";
        _runPause.IsEnabled = j.State == JobState.Paused || j.CanPause;
    }

    private void UpdateButtons()
    {
        var sel = _list.SelectedItems.OfType<JobSnapshot>().ToList();
        _pause.IsEnabled = sel.Any(j => j.State is JobState.Queued || (j.State == JobState.Running && j.CanPause));
        _resume.IsEnabled = sel.Any(j => j.State == JobState.Paused);
        _cancel.IsEnabled = sel.Any(j => j.IsActive);
        _showOutput.IsEnabled = sel.Count == 1 && sel[0].Output is { Length: > 0 };
        _clearFinished.IsEnabled = _jobs.Snapshots.Any(j => !j.IsActive);
    }

    /// <summary>The selected job's result (for a finished job) and its log.</summary>
    private void ShowSelected()
    {
        var j = Selected();
        _details.IsVisible = j is not null;
        if (j is null) { _logOf = null; return; }
        _result.IsVisible = !j.IsActive;
        _logCard.IsVisible = true;
        Grid.SetColumnSpan(_logCard, _result.IsVisible ? 1 : 2);
        Grid.SetColumn(_logCard, _result.IsVisible ? 1 : 0);
        _logCard.Margin = _result.IsVisible ? new Thickness(16, 0, 0, 0) : new Thickness(0);
        if (_result.IsVisible) _result.Content = ResultOf(j);
        _result.Header = new DockPanel { Children = { TagOf(j), new TextBlock { Text = DisplayText.Escape(j.Name), Classes = { "strong", "user" }, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center } } };
        if (_result.Header is DockPanel { Children: [Tag tag, ..] }) { DockPanel.SetDock(tag, Dock.Right); tag.Margin = new Thickness(8, 0, 0, 0); }
        if (_logOf != j.Id || j.IsActive) _ = LoadLogAsync(j.Id);
    }

    private static Tag TagOf(JobSnapshot j) => j.State switch
    {
        JobState.Completed when j.LeftOut > 0 => new Tag { Text = TrayText.LeftOutText(j)!.ToUpperInvariant(), Kind = TagKind.Warning },
        JobState.Completed => new Tag { Text = "Done", Kind = TagKind.Success },
        JobState.Failed => new Tag { Text = "Failed", Kind = TagKind.Danger },
        JobState.Canceled => new Tag { Text = "Canceled", Kind = TagKind.Neutral },
        _ => new Tag { Text = j.State.ToString(), Kind = TagKind.Accent },
    };

    private Control ResultOf(JobSnapshot j)
    {
        var tiles = new StatTiles();
        if (j.Kind == JobKind.Compress)
        {
            tiles.Tiles.Add(new StatTile { Label = "Original", Value = TrayText.Bytes(j.BytesIn) });
            double ratio = j.BytesIn > 0 ? Math.Clamp((double)j.BytesOut / j.BytesIn, 0, 1) : 0;
            tiles.Tiles.Add(new StatTile { Label = "Archive", Value = TrayText.Bytes(j.BytesOut), Caption = $"{ratio.ToString("P0", CultureInfo.CurrentCulture)} of the original", Bar = ratio });
        }
        else tiles.Tiles.Add(new StatTile { Label = j.Kind == JobKind.Test ? "Checked" : "Extracted", Value = TrayText.Bytes(j.BytesIn) });
        string time = $"{TrayText.Duration(j.Elapsed)}" + (j.Elapsed.TotalSeconds >= 1 && j.BytesIn > 0 ? $" at {TrayText.Bytes((long)(j.BytesIn / j.Elapsed.TotalSeconds))}/s" : "");
        var panel = new StackPanel { Spacing = 8, Children = { tiles, new TextBlock { Text = $"{TrayText.FinishedStatus(j)} · {time}", TextWrapping = TextWrapping.Wrap, Classes = { "body" }, Name = "Outcome" } } };
        if (j.LeftOut > 0)
        {
            foreach (var line in j.LeftOutDetails.Take(10))
                panel.Children.Add(new TextBlock { Text = DisplayText.Message(line), TextWrapping = TextWrapping.Wrap, Classes = { "caption", "user" } });
            if (j.LeftOutDetails.Count > 10 || j.LeftOut > j.LeftOutDetails.Count)
                panel.Children.Add(new TextBlock { Text = "Show all in the job log", Classes = { "caption" } });
        }
        return new ScrollViewer { Content = panel };
    }

    private async Task LoadLogAsync(Guid id)
    {
        _logOf = id;
        IReadOnlyList<string> lines;
        try { lines = await _jobs.LogAsync(id); }
        catch (HostUnavailableException) { lines = []; }
        if (_selected != id) return;
        _fullLog = string.Join(Environment.NewLine, lines.Select(DisplayText.Message));
        _log.Text = string.Join(Environment.NewLine, lines.TakeLast(400).Select(DisplayText.Message));
    }

    private void RefreshBanners()
    {
        _banners.Children.Clear();
        foreach (var item in Host.Staging.Pending)
        {
            var banner = new Banner { Kind = BannerKind.Info, Text = item.Description, ActionText = "Finish or leave…" };
            banner.ActionClick += async (_, _) =>
            {
                try
                {
                    if (await Ui.AskAsync(item.Description + " Finish now? Osmium moves the files where Extract here puts them.", "Finish", "Leave as it is"))
                        await Host.Staging.FinishAsync(item.Id);
                    else await Host.Staging.LeaveAsync(item.Id);
                }
                catch (HostUnavailableException e) { await Ui.ErrorAsync(e.Message); }
            };
            _banners.Children.Add(banner);
        }
        _banners.Margin = _banners.Children.Count > 0 ? new Thickness(0, 0, 0, 16) : new Thickness(0);
    }

    /// <summary>Selects the job with <paramref name="id"/>; completes once it is shown with its result and log.</summary>
    public async Task SelectJob(Guid id)
    {
        Refresh();
        var j = _list.Rows.OfType<JobSnapshot>().FirstOrDefault(x => x.Id == id);
        if (j is null) return;
        _list.SelectedItem = j;
        _selected = id;
        ShowSelected();
        await LoadLogAsync(id);
    }

    public void Activated() => Refresh();

    // The host outlives the window: the page listens only while it is shown, so a closed window can be collected.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _jobs.Changed += Refresh;
        Host.Staging.Changed += RefreshBanners;
        Refresh();
        RefreshBanners();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _jobs.Changed -= Refresh;
        Host.Staging.Changed -= RefreshBanners;
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private static void Reveal(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer) { Arguments = $"/select,\"{path}\"", UseShellExecute = false }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { AppLog.Warn("Explorer could not be opened: " + e.Message); }
    }
}
