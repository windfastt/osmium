using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Core.Text;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Host;
using Osmium.Ui.Pages.Parts;
using Osmium.Ui.Shell;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Pages;

/// <summary>
/// The Log page: Osmium's log as the tray process holds it (it also holds this window's lines), followed live. The
/// page keeps the last <see cref="Capacity"/> lines and says so once older ones are dropped; the log folder has every
/// line. Pause freezes the list while new lines keep arriving; the level choice and the search narrow what is shown;
/// Copy and Save as take the lines shown (Copy the selected ones when there are). Messages are shown escaped. Every
/// member here is part of what the shell, the host and the self-test call; each completes once the page shows the
/// result.
/// </summary>
[LayoutStrict]
public partial class LogPage : UserControl, IPage
{
    internal const string Lede = "Application events, Explorer commands, worker activity and errors.";
    /// <summary>How many lines the page keeps: as many as the tray process keeps in memory.</summary>
    internal const int Capacity = AppLog.Capacity;
    internal static readonly string[] Levels = ["All", "Errors", "Warnings", "Info"];

    /// <summary>Tests and the self-test: receives the copied text instead of the clipboard.</summary>
    internal static Func<string, Task>? ClipboardSeam;
    /// <summary>Tests and the self-test: receives the folder instead of Explorer.</summary>
    internal static Action<string>? OpenFolderSeam;

    private readonly PageHeader _header = new() { Title = "Log", Lede = Lede };
    private readonly TextBox _search = new() { PlaceholderText = "Search the log (Ctrl+F)", Width = 240 };
    private readonly SegmentedChoice _level = new() { Items = Levels, SelectedIndex = 0 };
    private readonly Button _pause, _copy, _save;
    private readonly TextBlock _note = PageParts.Caption();
    private readonly OsmiumList _list = new() { ListName = "Log lines" };
    private readonly EmptyState _empty = new() { Glyph = "Log" };
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(250) };

    /// <summary>The lines kept, oldest first; at most <see cref="Capacity"/>.</summary>
    private readonly List<LogRow> _ring = [];
    /// <summary>The lines shown while paused (a copy of <see cref="_ring"/> when Pause was pressed); null: live.</summary>
    private List<LogRow>? _frozen;
    private List<LogRow> _shown = [];
    /// <summary>How many of the host's entries were taken, and the last one taken: the host's list starts again after a
    /// new connection, which these tell apart from new lines.</summary>
    private long _taken; // entries of this connection already moved into the kept lines (dropped ones included)
    private int _connection;
    private long _dropped, _waiting;
    private bool _flushPosted, _listening, _filled;

    public LogPage() : this(HostLink.Offline()) { }

    public LogPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
        Styles.Add(PageStyles.CompactScrollBars());

        AutomationProperties.SetName(_search, "Search the log");
        AutomationProperties.SetName(_level, "Level");
        _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); Show(); };
        _search.TextChanged += (_, _) => { _searchDelay.Stop(); _searchDelay.Start(); };
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !string.IsNullOrEmpty(_search.Text)) { _search.Text = ""; _searchDelay.Stop(); Show(); e.Handled = true; }
        };
        _level.SelectionChanged += (_, _) => Show();

        _pause = PageParts.Button("Pause", TogglePause, name: "Pause the live log");
        _copy = PageParts.Button("Copy", () => _ = CopyAsync(), name: "Copy the lines shown");
        _save = PageParts.Button("Save as…", () => _ = SaveAsync(), name: "Save the lines shown as a file");
        var folder = PageParts.Button("Open log folder", () => _ = OpenFolderAsync(), name: "Open the log folder");
        ToolTip.SetTip(_copy, "Copies the selected lines, or every line shown when none is selected.");
        ToolTip.SetTip(_save, "Saves the lines shown, as the log file writes them.");

        var time = new OsmiumListColumn<LogRow>("Time", r => r.Time, null, ColumnClass.Text, 116, TimeCell);
        _list.Columns =
        [
            time,
            new OsmiumListColumn<LogRow>("Level", r => r.Word, null, ColumnClass.Text, 112, LevelCell),
            new OsmiumListColumn<LogRow>("Message", r => r.Message, null, ColumnClass.Flex, cell: MessageCell),
        ];
        _list.RowText = r => [((LogRow)r).Line];
        _list.EmptyState = _empty;
        _list.SelectionChanged += (_, _) => UpdateButtons();

        var tools = PageParts.Row(_search, _level);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _pause, _copy, _save, folder } };
        var top = new StackPanel { Spacing = 8, Children = { tools, _note } };
        AutomationProperties.SetLiveSetting(_note, AutomationLiveSetting.Polite);
        var body = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        top.Margin = new Thickness(0, 0, 0, 12);
        body.Children.AddRange([top, _list]);
        var card = PageParts.Card("Events", body, actions);
        Content = PageParts.Frame(_header, card);

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control)) { _search.Focus(); _search.SelectAll(); e.Handled = true; }
        };
        Show();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    internal OsmiumList List => _list;
    internal IReadOnlyList<LogRow> Shown => _shown;
    internal int Kept => _ring.Count;
    internal long Dropped => _dropped;
    internal bool Paused => _frozen is not null;
    internal string Note => _note.Text ?? "";
    internal Button PauseButton => _pause;
    internal string Spec => _header.Spec ?? "";

    /// <summary>Called each time the page is shown: takes the lines that arrived and shows the newest.</summary>
    public void Activated()
    {
        Take();
        ShowNow(follow: true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_listening) return;
        _listening = true;
        Host.Log.Changed += OnLogChanged;
        Take();
        ShowNow(follow: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_listening) Host.Log.Changed -= OnLogChanged;
        _listening = false;
        _searchDelay.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLogChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(OnLogChanged); return; }
        Take();
        // Lines often come in bursts: the list is rebuilt once per burst.
        if (_flushPosted) return;
        _flushPosted = true;
        Dispatcher.UIThread.Post(() => { _flushPosted = false; Show(); }, DispatcherPriority.Background);
    }

    /// <summary>Moves the host's new entries into the kept lines, dropping the oldest past <see cref="Capacity"/>.</summary>
    private void Take()
    {
        var log = Host.Log;
        var all = log.Entries;
        long received = log.Received;
        if (log.Connection != _connection)
        {
            // A new connection: the tray process sent its lines again from the start.
            _ring.Clear();
            _taken = 0;
            _dropped = 0;
            _connection = log.Connection;
        }
        long added = received - _taken;
        if (added <= 0) return;
        // Only the last Capacity entries can stay, and only those the host still holds can be read.
        long first = received - all.Count; // the number of all[0]
        long from = Math.Max(Math.Max(_taken, received - Capacity), first);
        _dropped += from - _taken;
        long seq = _ring.Count > 0 ? _ring[^1].Seq + 1 : _dropped;
        for (long n = from; n < received; n++) _ring.Add(LogRow.Of(all[(int)(n - first)], seq++));
        int over = _ring.Count - Capacity;
        if (over > 0)
        {
            _ring.RemoveRange(0, over);
            _dropped += over;
        }
        _taken = received;
        if (_frozen is not null) _waiting += added;
    }

    private void Show() => ShowNow(follow: false);

    /// <summary>Rebuilds the list from the kept lines (or the frozen ones), keeping the selection, and keeps the newest
    /// line in view when the list was at its end or <paramref name="follow"/> asks for it.</summary>
    private void ShowNow(bool follow)
    {
        var scroll = _list.Inner.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        bool atEnd = !_filled || scroll is null || scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 2;
        var selected = _list.SelectedItems.OfType<LogRow>().ToList();
        var before = _shown;

        var source = _frozen ?? _ring;
        int level = _level.SelectedIndex;
        string query = (_search.Text ?? "").Trim();
        var shown = new List<LogRow>(source.Count);
        foreach (var r in source)
            if (Matches(r, level, query)) shown.Add(r);
        bool changed = shown.Count != _shown.Count || !shown.SequenceEqual(_shown, ReferenceEqualityComparer.Instance);
        _shown = shown;
        if (changed)
        {
            _list.ItemsSource = shown;
            var keep = new HashSet<LogRow>(shown, ReferenceEqualityComparer.Instance);
            foreach (var r in selected)
                if (keep.Contains(r)) _list.Inner.SelectedItems?.Add(r);
            _filled = true;
            if (atEnd || follow) Dispatcher.UIThread.Post(() => ScrollToEnd(), DispatcherPriority.Background);
            else if (scroll is not null)
            {
                // Lines dropped above the view move it up: keep the same lines in view.
                int gone = before.TakeWhile(r => shown.Count == 0 || r.Seq < shown[0].Seq).Count();
                var offset = scroll.Offset;
                Dispatcher.UIThread.Post(() => scroll.Offset = new Vector(offset.X, Math.Max(0, offset.Y - gone * 30)), DispatcherPriority.Background);
            }
        }
        else if (follow) Dispatcher.UIThread.Post(() => ScrollToEnd(), DispatcherPriority.Background);

        UpdateTexts(level, query);
        UpdateButtons();
    }

    private void ScrollToEnd()
    {
        if (_shown.Count > 0) _list.Inner.ScrollIntoView(_shown[^1]);
    }

    internal static bool Matches(LogRow r, int level, string query) =>
        (level switch { 1 => r.Kind == LogKind.Error, 2 => r.Kind == LogKind.Warning, 3 => r.Kind == LogKind.Info, _ => true })
        && (query.Length == 0 || r.Message.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || r.Word.Contains(query, StringComparison.CurrentCultureIgnoreCase) || r.Time.Contains(query, StringComparison.Ordinal));

    private void UpdateTexts(int level, string query)
    {
        var c = CultureInfo.CurrentCulture;
        int errors = 0, warnings = 0;
        foreach (var r in _ring)
            if (r.Kind == LogKind.Error) errors++;
            else if (r.Kind == LogKind.Warning) warnings++;
        _header.Spec = string.Format(c, "LOG · {0:N0} {1} · {2:N0} {3} · {4:N0} {5}",
            _ring.Count, _ring.Count == 1 ? "EVENT" : "EVENTS", errors, errors == 1 ? "ERROR" : "ERRORS",
            warnings, warnings == 1 ? "WARNING" : "WARNINGS");

        var parts = new List<string>();
        if (_frozen is not null)
            parts.Add(_waiting == 0 ? "Paused. New lines wait until you resume."
                : string.Format(c, "Paused. {0:N0} new {1} until you resume.", _waiting, _waiting == 1 ? "line waits" : "lines wait"));
        var source = _frozen ?? _ring;
        if (level != 0 || query.Length > 0)
            parts.Add(string.Format(c, "{0:N0} of {1:N0} lines match.", _shown.Count, source.Count));
        if (_dropped > 0)
            parts.Add(string.Format(c, "Showing the last {0:N0} lines; the log folder has every line.", Capacity));
        _note.Text = string.Join(" ", parts);
        _note.IsVisible = parts.Count > 0;

        if (source.Count == 0)
        {
            _empty.Title = "Nothing logged yet";
            _empty.Hint = "Osmium's events appear here as they happen: jobs, Explorer commands, worker activity and errors.";
        }
        else
        {
            _empty.Title = "No lines match";
            _empty.Hint = "Try another word or level.";
        }
    }

    private void UpdateButtons()
    {
        bool any = _shown.Count > 0;
        _copy.IsEnabled = any;
        _save.IsEnabled = any;
        AutomationProperties.SetName(_copy, _list.SelectedItems.Count > 0 ? "Copy the selected lines" : "Copy the lines shown");
        _pause.Content = _frozen is null ? "Pause" : "Resume";
        AutomationProperties.SetName(_pause, _frozen is null ? "Pause the live log" : "Resume the live log");
    }

    /// <summary>Pause freezes the list (new lines still arrive and are kept); Resume shows them.</summary>
    internal void TogglePause()
    {
        if (_frozen is null) { _frozen = [.. _ring]; _waiting = 0; }
        else { _frozen = null; _waiting = 0; }
        ShowNow(follow: _frozen is null);
    }

    /// <summary>Shows the lines of one level (0 all, 1 errors, 2 warnings, 3 info) that contain <paramref name="text"/>.</summary>
    internal void Filter(int level, string text)
    {
        _level.SelectedIndex = level;
        _search.Text = text;
        _searchDelay.Stop();
        Show();
    }

    /// <summary>The text Copy and Save as write: the selected lines (only when <paramref name="selection"/>), else
    /// every line shown, as the log file has them, one per line.</summary>
    internal string TextOf(bool selection)
    {
        var rows = selection && _list.SelectedItems.Count > 0
            ? _shown.Where(new HashSet<object>(_list.SelectedItems, ReferenceEqualityComparer.Instance).Contains)
            : _shown;
        var sb = new StringBuilder();
        foreach (var r in rows) sb.Append(r.Line).Append(Environment.NewLine);
        return sb.ToString();
    }

    internal async Task CopyAsync()
    {
        string text = TextOf(selection: true);
        if (text.Length == 0) return;
        if (ClipboardSeam is { } seam) { await seam(text); return; }
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    /// <summary>Saves the lines shown to a file the user picks. The text goes to a temporary file beside it first, so a
    /// failed save never leaves a part of the log looking like all of it.</summary>
    internal async Task SaveAsync(string? path = null)
    {
        string text = TextOf(selection: false);
        if (text.Length == 0) return;
        path ??= await Ui.PickSaveFileAsync("Save the log as", $"osmium-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt", [new FileType("Text file", ["*.txt"])]);
        if (path is null) return;
        string temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, text, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            try { File.Delete(temp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            await Ui.ErrorAsync("The log could not be saved: " + DisplayText.Escape(e.Message), path: DisplayText.Escape(path));
        }
    }

    internal async Task OpenFolderAsync()
    {
        string dir = AppPaths.LogDir;
        if (!Directory.Exists(dir))
        {
            await Ui.InfoAsync("Nothing has been written to the log folder yet: " + DisplayText.Escape(dir));
            return;
        }
        if (OpenFolderSeam is { } seam) { seam(dir); return; }
        if (!OperatingSystem.IsWindows()) return;
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer) { ArgumentList = { dir }, UseShellExecute = false }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { AppLog.Warn("Explorer could not be opened: " + e.Message); }
    }

    // ------------------------------------------------------------------ cells

    private static Control TimeCell(LogRow r)
    {
        var t = new TextBlock { Text = r.Time, Classes = { "mono" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) };
        t.Bind(TextBlock.ForegroundProperty, t.GetResourceObservable(Tokens.TextSecondary));
        return t;
    }

    /// <summary>A dot in the level's colour and the level's word (the word carries the meaning).</summary>
    private static Control LevelCell(LogRow r)
    {
        var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
        dot.Bind(Border.BackgroundProperty, dot.GetResourceObservable(r.Kind switch
        {
            LogKind.Error => Tokens.Danger,
            LogKind.Warning => Tokens.Warning,
            _ => Tokens.Muted,
        }));
        var text = new TextBlock { Text = r.Word, VerticalAlignment = VerticalAlignment.Center };
        if (r.Kind == LogKind.Error) text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(Tokens.Danger));
        var cell = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 0), Children = { dot, text } };
        AutomationProperties.SetName(cell, r.Word);
        return cell;
    }

    private static Control MessageCell(LogRow r)
    {
        var t = new TextBlock
        {
            Text = r.Message, Classes = { "user" }, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 0),
        };
        if (r.Message.Length > 80) ToolTip.SetTip(t, r.Message);
        return t;
    }
}

internal enum LogKind { Info, Warning, Error, Other }

/// <summary>One line of the Log page: the entry with its texts made once (the message escaped).</summary>
internal sealed class LogRow
{
    private LogRow(LogEntry entry, long seq, LogKind kind, string word, string message)
    {
        Entry = entry;
        Seq = seq;
        Kind = kind;
        Word = word;
        Message = message;
        Time = entry.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        Line = AppLog.Format(entry with { Level = DisplayText.Escape(entry.Level), Message = message });
    }

    public LogEntry Entry { get; }
    /// <summary>The line's place in the session (counting dropped lines), oldest first.</summary>
    public long Seq { get; }
    public LogKind Kind { get; }
    public string Word { get; }
    public string Message { get; }
    public string Time { get; }
    /// <summary>The line as the log file has it ("HH:mm:ss.fff [level] message"), escaped.</summary>
    public string Line { get; }

    public static LogRow Of(LogEntry e, long seq)
    {
        var (kind, word) = e.Level switch
        {
            "error" => (LogKind.Error, "Error"),
            "warn" or "warning" => (LogKind.Warning, "Warning"),
            "info" => (LogKind.Info, "Info"),
            _ => (LogKind.Other, DisplayText.Escape(e.Level)),
        };
        return new LogRow(e, seq, kind, word, DisplayText.Escape(e.Message));
    }
}
