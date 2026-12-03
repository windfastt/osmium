using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Osmium.Core.Analysis;
using Osmium.Core.Planning;
using Osmium.Desktop.Ipc;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Tray;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Host;
using Osmium.Ui.Passwords;
using Osmium.Ui.Shell;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Pages;

/// <summary>One input on the Compress page.</summary>
internal sealed record CompressRow(string Path, string Name, string Folder, bool IsFolder, long? Size, string Detected, string Plan)
{
    public string SizeText => IsFolder && Size is null ? "folder" : Size is { } s ? TrayText.Bytes(s) : "";
    /// <summary>What the analysis found in detail ("BMP 400×300 24-bit"): the Detected type cell's tooltip.</summary>
    public string? DetectedDetail { get; init; }
}

/// <summary>
/// The Compress page, built from the kit as the product page's sections are: a header with live facts, the toolbar,
/// the list of files and folders in a card (an empty state that invites a drop), and the action card: the format
/// (.osa or ZIP) with one line that says what it means, where to save, Encrypt, a summary and Compress, the page's one
/// primary button. Every member the shell, the host and the self-test call completes once the page shows the result.
/// </summary>
[LayoutStrict]
public partial class CompressPage : UserControl, IFileDropTarget, IUnsavedChanges, IPage
{
    public const string OsaFormat = "Osmium archive (.osa)", ZipFormat = "ZIP file";
    public const string OsaLede = "Drop files or folders here. Right-click a file to tune its pipeline by hand or let Osmium search for the best one.";
    public const string ZipLede = "Drop files or folders here. They are packed into a standard ZIP file that Windows Explorer opens without extra software.";
    public const string OsaLine = "Opens with Osmium; can be encrypted.";
    public const string ZipLine = "A standard ZIP file; opens in Windows Explorer without extra software. Photos, videos and other compressed files are stored as they are. Never encrypted.";
    public const string ZipNoEncryption = "ZIP files made by Osmium are not encrypted. For a password, choose .osa: it hides the file names and makes every guess slow (Argon2id).";
    public const string RecycleOsa = "After a verified compression, the originals go to the Recycle Bin";
    public const string RecycleZip = "The Recycle Bin option applies to .osa archives; the originals stay";

    private readonly ObservableCollection<CompressRow> _rows = [];
    private readonly Dictionary<string, string> _patches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileAnalysis> _analysis = new(StringComparer.OrdinalIgnoreCase);
    private readonly PageHeader _header = new() { Title = "Compress", Lede = OsaLede };
    private readonly OsmiumList _list = new() { ListName = "Files and folders to compress" };
    private readonly EmptyState _empty = new()
    {
        Glyph = "Compress", Title = "Nothing to compress yet", HighlightTitle = "Release to add",
        Hint = "Drop files or folders here, or press Ctrl+V to paste them from Explorer.", ActionText = "Add files…",
    };
    private readonly ProfileButton _profile = new() { MinWidth = 140, Name = "Profile" };
    private readonly SegmentedChoice _format = new() { Items = [OsaFormat, ZipFormat], SelectedIndex = 0, Name = "Format" };
    private readonly TextBlock _formatLine = new() { Text = OsaLine, Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, Name = "FormatLine" };
    private readonly TextBox _output = new() { Name = "SaveAs", Classes = { "user" } };
    private readonly CheckBox _encrypt = new() { Content = "Encrypt with a password", Name = "Encrypt" };
    private readonly TextBlock _encryptLine = new() { Text = ZipNoEncryption, Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, IsVisible = false, Name = "EncryptLine" };
    private readonly TextBlock _recycleLine = new() { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, IsVisible = false, Name = "RecycleLine" };
    private readonly TextBlock _summary = new() { Classes = { "strong" }, TextWrapping = TextWrapping.Wrap, Name = "Summary" };
    private readonly TextBlock _profileLine = new() { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, Name = "ProfileLine" };
    private readonly Button _compress = new() { Content = "Compress", Classes = { "primary", "large" }, IsDefault = false, Name = "Compress" };
    private readonly Button _analyze = new() { Content = "Analyze" };
    private readonly Button _remove = new() { Content = "Remove" };
    private readonly Button _clear = new() { Content = "Clear" };
    private readonly MenuItem[] _patchItems;
    private RuleSet _globalRules = new();
    private CancellationTokenSource? _analyzeCts, _sizeCts;
    private bool _started;
    private string _autoOutput = "";

    public CompressPage() : this(HostLink.Offline()) { }

    public CompressPage(HostLink host)
    {
        Host = host;
        InitializeComponent();

        var s = host.Settings.Current;
        var profiles = Profile.All.Where(p => !p.Experimental || s.Experimental is { Enabled: true, Exhaustive: true }).Select(p => Word(p.Name)).ToList();
        _profile.ItemsSource = profiles;
        _profile.SelectedItem = profiles.FirstOrDefault(p => p == s.Compression.Profile.ToString()) ?? "Balanced";
        _profile.SelectionChanged += () => { RefreshPlans(); UpdateFacts(); };
        _encrypt.IsChecked = s.Security.EncryptByDefault;

        // Toolbar (wraps): adding and removing, then the profile and Analyze.
        var addFiles = new Button { Content = "Add files…" };
        var addFolder = new Button { Content = "Add folder…" };
        addFiles.Click += async (_, _) => await BrowseFilesAsync();
        addFolder.Click += async (_, _) => await BrowseFolderAsync();
        _remove.Click += (_, _) => RemoveSelected();
        _clear.Click += (_, _) => Clear();
        _analyze.Click += async (_, _) => await AnalyzeAsync();
        var profileLabel = new TextBlock { Text = "Profile", Classes = { "strong" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var toolbar = new WrapPanel { Name = "Toolbar", Margin = new Thickness(0, 16, 0, 16), ItemSpacing = 8, LineSpacing = 8,
            Children = { addFiles, addFolder, _remove, _clear, profileLabel, _profile, _analyze } };

        // The list card.
        _list.Columns = Columns(wide: false);
        _list.ItemsSource = _rows;
        _list.EmptyState = _empty;
        _list.RowText = r => r is CompressRow c ? [c.Name, c.Folder, c.SizeText, c.Detected, c.Plan] : [];
        _list.SelectionChanged += (_, _) => UpdateButtons();
        _list.RowActivated += async (_, _) => await TuneAsync(deep: false);
        _empty.ActionClick += async (_, _) => await BrowseFilesAsync();
        _list.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Delete) { RemoveSelected(); e.Handled = true; } }, RoutingStrategies.Tunnel);
        var tune = Item("Tune pipeline…", async () => await TuneAsync(deep: false));
        var deep = Item("Deep auto-tune…", async () => await TuneAsync(deep: true));
        var store = Item("Store as-is", () => { Patch("store"); return Task.CompletedTask; });
        var exclude = Item("Exclude", () => { Patch("exclude"); return Task.CompletedTask; });
        var clearPatch = Item("Clear patch", () => { Patch(null); return Task.CompletedTask; });
        var asRule = Item("Save patch as global rule", SavePatchAsRuleAsync);
        _patchItems = [tune, deep, store, exclude, clearPatch, asRule];
        _list.ContextMenu = new ContextMenu
        {
            ItemsSource = new object[]
            {
                tune, deep, store, exclude, clearPatch, new Separator(), asRule,
                Item("Open containing folder", () => { if (SelectedRows().FirstOrDefault() is { } r) Reveal(r.Path); return Task.CompletedTask; }),
                Item("Remove", () => { RemoveSelected(); return Task.CompletedTask; }),
            },
        };
        var listCard = new Card { Content = _list, Name = "ListCard", Padding = new Thickness(0) };

        // The action card: format, its line, Save as, Encrypt, the summary and Compress.
        _format.SelectionChanged += (_, _) => ApplyFormat();
        AutomationProperties.SetName(_format, "Format");
        // A name the user typed or picked is never replaced: the box differs from the name Osmium last put there.
        AutomationProperties.SetName(_output, "Save as");
        var browse = new Button { Content = "Browse…" };
        browse.Click += async (_, _) => await BrowseOutputAsync();
        var saveLabel = new TextBlock { Text = "Save as", Classes = { "strong" }, VerticalAlignment = VerticalAlignment.Center, Width = 72 };
        var saveRow = new DockPanel { Children = { saveLabel, browse, _output } };
        DockPanel.SetDock(saveLabel, Dock.Left);
        DockPanel.SetDock(browse, Dock.Right);
        browse.Margin = new Thickness(8, 0, 0, 0);
        _compress.Click += (_, _) => StartCompression();
        AutomationProperties.SetName(_compress, "Compress");
        var facts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _summary, _profileLine } };
        var bottom = new DockPanel { Children = { _compress, facts } };
        DockPanel.SetDock(_compress, Dock.Right);
        _compress.Margin = new Thickness(16, 0, 0, 0);
        var actions = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                _format, _formatLine,
                new Border { Height = 4 },
                saveRow, _encrypt, _encryptLine, _recycleLine,
                new Border { Height = 1, Margin = new Thickness(0, 4) },
                bottom,
            },
        };
        if (actions.Children[^2] is Border rule) rule.Bind(Border.BackgroundProperty, this.GetResourceObservable(Tokens.LineSoft));
        var actionCard = new Card { Content = actions, Name = "ActionCard", Margin = new Thickness(0, 16, 0, 0) };

        var root = new DockPanel { Children = { _header, toolbar, actionCard, listCard } };
        DockPanel.SetDock(_header, Dock.Top);
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(actionCard, Dock.Bottom);
        root.Bind(MarginProperty, this.GetResourceObservable("PagePadding"));
        Content = root;

        AddHandler(DragDrop.DragEnterEvent, (_, e) => _list.DropHighlight = CanDrop(PathsOf(e)));
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => _list.DropHighlight = false);
        AddHandler(DragDrop.DropEvent, (_, _) => _list.DropHighlight = false, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPasteKey, RoutingStrategies.Tunnel);
        SizeChanged += (_, e) => SetWide(e.NewSize.Width >= 1000);
        ApplyFormat();
        UpdateRecycleLine();
        UpdateButtons();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    // ------------------------------------------------------------------ the list

    private bool _wide;

    private void SetWide(bool wide)
    {
        if (wide == _wide) return;
        _wide = wide;
        _list.Columns = Columns(wide);
    }

    /// <summary>Name (the flexible column), Folder (only when the page is wide; a middle ellipsis keeps the drive and
    /// the last folder), Size, Detected type and Plan.</summary>
    private static IReadOnlyList<OsmiumListColumn> Columns(bool wide)
    {
        var name = new OsmiumListColumn<CompressRow>("Name", r => r.Name, (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase), ColumnClass.Flex);
        var folder = new OsmiumListColumn<CompressRow>("Folder", r => r.Folder, (a, b) => string.Compare(a.Folder, b.Folder, StringComparison.CurrentCultureIgnoreCase), ColumnClass.Text, 220,
            r => new MiddleEllipsis { FullText = r.Folder, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) });
        var size = new OsmiumListColumn<CompressRow>("Size", r => r.SizeText, (a, b) => Nullable.Compare(a.Size, b.Size), ColumnClass.Number, 90);
        var type = new OsmiumListColumn<CompressRow>("Detected type", r => r.Detected, (a, b) => string.CompareOrdinal(a.Detected, b.Detected), ColumnClass.Text, 150,
            r => new TextBlock { Text = r.Detected, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0), [ToolTip.TipProperty] = r.DetectedDetail });
        var plan = new OsmiumListColumn<CompressRow>("Plan", r => r.Plan, (a, b) => string.CompareOrdinal(a.Plan, b.Plan), ColumnClass.Text, 210);
        return wide ? [name, folder, size, type, plan] : [name, size, type, plan];
    }

    /// <summary>A detected kind in words.</summary>
    internal static string KindWords(CompatClass c) => c switch
    {
        CompatClass.Incompressible => "Compressed",
        CompatClass.CodeX86 => "Program (x86)",
        CompatClass.CodeArm64 => "Program (ARM64)",
        CompatClass.Utf16Text => "Text (UTF-16)",
        CompatClass.Structured => "Records",
        _ => c.ToString(),
    };

    /// <summary>A disabled control's words in Muted, as the kit's disabled buttons are; its own colours again when it
    /// is enabled.</summary>
    private static void Dim(Control c)
    {
        void Apply()
        {
            foreach (var t in c.GetVisualDescendants().OfType<TextBlock>())
                if (c.IsEnabled) t.ClearValue(TextBlock.ForegroundProperty);
                else if (!t.IsSet(TextBlock.ForegroundProperty)) t.Bind(TextBlock.ForegroundProperty, t.GetResourceObservable(Tokens.DisabledText));
        }
        Apply();
        if (c.Tag is not "dimmed")
        {
            c.Tag = "dimmed";
            c.LayoutUpdated += (_, _) => { if (!c.IsEnabled) Apply(); };
            c.PropertyChanged += (_, e) => { if (e.Property == IsEnabledProperty) Apply(); };
        }
    }

    private static MenuItem Item(string header, Func<Task> click)
    {
        var m = new MenuItem { Header = header };
        m.Click += async (_, _) => await click();
        return m;
    }

    /// <summary>The listed paths, in order.</summary>
    internal IReadOnlyList<string> Paths => _rows.Select(r => r.Path).ToList();

    /// <summary>The list control (tests).</summary>
    internal OsmiumList List => _list;

    private List<CompressRow> SelectedRows() => _list.SelectedItems.OfType<CompressRow>().ToList();

    /// <summary>Adds files and folders to the list (absolute paths). Paths that no longer exist are left out and said;
    /// a path already listed is not added twice.</summary>
    public void AddPaths(IEnumerable<string> paths)
    {
        var known = _rows.Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        foreach (var raw in paths)
        {
            string p;
            try { p = Path.GetFullPath(raw); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { missing.Add(raw); continue; }
            if (!known.Add(p)) continue;
            bool folder = Directory.Exists(p);
            long? size = null;
            if (!folder)
            {
                try { size = new FileInfo(p).Length; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { missing.Add(p); continue; }
            }
            _rows.Add(new CompressRow(p, Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } n ? n : p,
                Path.GetDirectoryName(p) ?? "", folder, size, folder ? "folder" : "", "auto"));
        }
        if (missing.Count > 0)
            AppLog.Warn($"Compress page: {missing.Count} item(s) no longer exist or cannot be read and were not added: {string.Join(", ", missing.Take(5))}");
        if (_rows.Count > 0 && _started) _started = false;
        UpdateOutputName();
        RefreshPlans();
        MeasureFolders();
        UpdateFacts();
        UpdateButtons();
    }

    private void RemoveSelected()
    {
        var gone = SelectedRows();
        if (gone.Count == 0) return;
        _analyzeCts?.Cancel();
        foreach (var r in gone)
        {
            _rows.Remove(r);
            _patches.Remove(r.Path);
            _analysis.Remove(r.Path);
        }
        UpdateOutputName();
        RefreshPlans();
        UpdateFacts();
        UpdateButtons();
    }

    /// <summary>Empties the list (its Clear command; also the self-test between its jobs).</summary>
    internal void Clear()
    {
        _analyzeCts?.Cancel();
        _sizeCts?.Cancel();
        _rows.Clear();
        _patches.Clear();
        _analysis.Clear();

        UpdateOutputName();
        UpdateFacts();
        UpdateButtons();
    }

    /// <summary>Folder sizes for the summary, counted in the background (cancelled when the list changes).</summary>
    private void MeasureFolders()
    {
        _sizeCts?.Cancel();
        var folders = _rows.Where(r => r.IsFolder && r.Size is null).Select(r => r.Path).ToList();
        if (folders.Count == 0) return;
        var cts = _sizeCts = new CancellationTokenSource();
        var ct = cts.Token;
        _ = Task.Run(() =>
        {
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var f in folders)
            {
                long total = 0;
                try { foreach (var fi in new DirectoryInfo(f).EnumerateFiles("*", options)) { if (ct.IsCancellationRequested) return sizes; total += fi.Length; } }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                sizes[f] = total;
            }
            return sizes;
        }, ct).ContinueWith(t =>
        {
            if (ct.IsCancellationRequested || t.IsFaulted) return;
            for (int i = 0; i < _rows.Count; i++)
                if (_rows[i].IsFolder && t.Result.TryGetValue(_rows[i].Path, out var size)) _rows[i] = _rows[i] with { Size = size };
            UpdateFacts();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // ------------------------------------------------------------------ format, output, facts

    /// <summary>Whether ZIP is chosen.</summary>
    internal bool IsZip => _format.SelectedIndex == 1;

    /// <summary>Chooses the format: false for an .osa archive, true for a ZIP file (tests and the self-test).</summary>
    internal void SelectFormat(bool zip) => _format.SelectedIndex = zip ? 1 : 0;

    private void ApplyFormat()
    {
        bool zip = IsZip;
        _header.Lede = zip ? ZipLede : OsaLede;
        _formatLine.Text = zip ? ZipLine : OsaLine;
        // With ZIP: what does not apply is off, and the line under Encrypt says why.
        _profile.IsEnabled = !zip;
        _analyze.IsEnabled = !zip && _rows.Count > 0;
        _encrypt.IsEnabled = !zip;
        Dim(_encrypt);
        _encryptLine.IsVisible = zip;
        foreach (var m in _patchItems) m.IsEnabled = !zip;
        // The output's extension follows the format.
        string text = _output.Text ?? "";
        if (text.Length > 0)
        {
            string swapped = zip
                ? (text.EndsWith(".osa", StringComparison.OrdinalIgnoreCase) ? text[..^4] + ".zip" : text)
                : (text.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? text[..^4] + ".osa" : text);
            if (swapped != text) SetOutput(swapped);
        }
        RefreshPlans();
        UpdateRecycleLine();
        UpdateFacts();
    }

    private string Extension => IsZip ? ".zip" : ".osa";

    private void SetOutput(string text)
    {
        _autoOutput = text;
        _output.Text = text;
    }

    /// <summary>The user typed or picked the archive's name (the box no longer holds the name Osmium put there).</summary>
    private bool OutputEdited => (_output.Text ?? "").Length > 0 && !string.Equals(_output.Text, _autoOutput, StringComparison.Ordinal);

    /// <summary>The archive's name from the list, made unique once in the folder it goes to; never replaces a name the
    /// user typed.</summary>
    private void UpdateOutputName()
    {
        if (OutputEdited && _rows.Count > 0) return;
        if (_rows.Count == 0) { SetOutput(""); return; }
        var s = Host.Settings.Current;
        string? folder = s.General.Output == OutputLocation.Folder && Directory.Exists(s.General.OutputFolder) ? s.General.OutputFolder : null;
        SetOutput(InvocationCoalescer.ArchiveNameFor(Paths, Extension, folder));
    }

    private void OnSettingsChanged()
    {
        UpdateRecycleLine();
        RefreshPlans();
    }

    private void UpdateRecycleLine()
    {
        bool on = Host.Settings.Current.Compression.RecycleOriginals;
        _recycleLine.IsVisible = on;
        _recycleLine.Text = IsZip ? RecycleZip : RecycleOsa;
    }

    /// <summary>The selected profile's name as jobs take it ("balanced").</summary>
    private string ProfileName => (_profile.SelectedItem as string ?? "Balanced").ToLowerInvariant();

    private static string Word(string name) => char.ToUpperInvariant(name[0]) + name[1..];

    private long KnownBytes => _rows.Sum(r => r.Size ?? 0);

    private static string Items(int n) => n == 1 ? "1 item" : $"{n.ToString("N0", CultureInfo.CurrentCulture)} items";

    /// <summary>The spec line and the summary: this job's own facts only (items, size, profile or ZIP).</summary>
    private void UpdateFacts()
    {
        string profile = ProfileName;
        string profileWord = char.ToUpperInvariant(profile[0]) + profile[1..];
        string size = TrayText.Bytes(KnownBytes);
        string format = IsZip ? "ZIP" : "Profile " + profileWord;
        _header.Spec = _rows.Count == 0 ? $"Compress · {format}" : $"Compress · {Items(_rows.Count)} · {size} · {format}";
        string description = IsZip ? "Deflate" : Profile.All.FirstOrDefault(p => p.Name == profile)?.Description ?? "";
        _summary.Text = _rows.Count == 0 ? "Add files or folders to compress." : $"{Items(_rows.Count)} · {size} · {(IsZip ? "ZIP file" : profileWord)}";
        _profileLine.Text = IsZip ? "Deflate; files that are compressed already are stored as they are." : description;
    }

    private void UpdateButtons()
    {
        bool any = _rows.Count > 0;
        _remove.IsEnabled = SelectedRows().Count > 0;
        _clear.IsEnabled = any;
        _analyze.IsEnabled = any && !IsZip;
        _compress.IsEnabled = any;
    }

    // ------------------------------------------------------------------ plans, analysis, patches

    private void RefreshPlans()
    {
        var s = Host.Settings.Current;
        var roots = CompressPreview.RootNames(Paths);
        var patches = JobPatches();
        var stored = Osmium.Core.Archives.Zip.ZipWriter.StoredExtensions;
        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            string plan;
            if (IsZip) plan = r.IsFolder ? "ZIP: Deflate or stored" : CompressPreview.ZipPlanText(r.Path, stored);
            else
            {
                _analysis.TryGetValue(r.Path, out var a);
                plan = CompressPreview.PlanText(s, ProfileName, patches, _globalRules, roots[i], r.Size ?? 0, r.IsFolder ? null : a,
                    _patches.GetValueOrDefault(r.Path));
            }
            if (plan != r.Plan) _rows[i] = r with { Plan = plan };
        }
    }

    /// <summary>The page's patches as job rules, keyed to the archive path the scanner gives each input.</summary>
    private List<Rule> JobPatches()
    {
        var roots = CompressPreview.RootNames(Paths);
        var rules = new List<Rule>();
        for (int i = 0; i < _rows.Count; i++)
            if (_patches.TryGetValue(_rows[i].Path, out var patch)) rules.Add(CompressPreview.PatchRule(roots[i], _rows[i].IsFolder, patch));
        return rules;
    }

    /// <summary>Analyzes the listed files (at most eight at a time, like the planner); Clear, Remove, leaving the page or
    /// a new analysis stop it, and results for files no longer listed are dropped. Completes once the result is shown.</summary>
    public async Task AnalyzeAsync()
    {
        _analyzeCts?.Cancel();
        var cts = _analyzeCts = new CancellationTokenSource();
        var ct = cts.Token;
        var files = _rows.Where(r => !r.IsFolder).Select(r => r.Path).ToList();
        var results = new System.Collections.Concurrent.ConcurrentDictionary<string, FileAnalysis>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount), CancellationToken = ct },
                (f, c) =>
                {
                    try { results[f] = Sniffer.Analyze(f, 16); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    return ValueTask.CompletedTask;
                });
        }
        catch (OperationCanceledException) { return; }
        if (ct.IsCancellationRequested) return;
        var listed = Paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (f, a) in results)
            if (listed.Contains(f)) _analysis[f] = a;
        for (int i = 0; i < _rows.Count; i++)
            if (_analysis.TryGetValue(_rows[i].Path, out var a)) _rows[i] = _rows[i] with { Detected = KindWords(a.Class), DetectedDetail = a.Format };
        RefreshPlans();
    }

    /// <summary>Selects a profile by its name ("balanced", "max").</summary>
    public void SelectProfile(string profile)
    {
        if (_profile.ItemsSource is IEnumerable<string> names && names.FirstOrDefault(n => string.Equals(n, profile, StringComparison.OrdinalIgnoreCase)) is { } shown)
            _profile.SelectedItem = shown;
    }

    private void Patch(string? value)
    {
        foreach (var r in SelectedRows())
            if (value is null) _patches.Remove(r.Path); else _patches[r.Path] = value;
        RefreshPlans();
    }

    private async Task TuneAsync(bool deep)
    {
        if (IsZip) return;
        var r = SelectedRows().FirstOrDefault();
        if (r is null || r.IsFolder)
        {
            await Ui.InfoAsync("Select a single file to tune. Folders can be patched with Store as-is or Exclude.");
            return;
        }
        var dialog = new TuneDialog(Host, r.Path, _patches.GetValueOrDefault(r.Path), ProfileName, deep);
        await dialog.ShowModalAsync();
        ApplyTuned(r.Path, dialog.Pipeline);
    }

    /// <summary>The Tune dialog's pipeline (chosen with OK) becomes the file's patch; Cancel (null) changes nothing.</summary>
    internal void ApplyTuned(string path, string? pipeline)
    {
        if (pipeline is null || !_rows.Any(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase))) return;
        _patches[path] = pipeline;
        RefreshPlans();
    }

    /// <summary>The patches as the job will get them (tests).</summary>
    internal IReadOnlyList<Rule> Patches => JobPatches();

    private async Task SavePatchAsRuleAsync()
    {
        var r = SelectedRows().FirstOrDefault();
        if (r is null || !_patches.TryGetValue(r.Path, out var patch)) { await Ui.InfoAsync("Select a patched file first."); return; }
        try
        {
            var rules = RuleSet.Parse(await Host.Rules.LoadAsync(), RuleSet.LayerGlobal);
            rules.Rules.Add(CompressPreview.PatchRule(r.Name, r.IsFolder, patch, global: true));
            if (await Host.Rules.SaveAsync(rules.ToJson()) is { } problem) { await Ui.ErrorAsync(problem); return; }
            _globalRules = rules;
            await Ui.InfoAsync($"Saved a rule for **/{r.Name} to the rules.");
        }
        catch (HostUnavailableException e) { await Ui.ErrorAsync(e.Message); }
    }

    // ------------------------------------------------------------------ compressing

    /// <summary>
    /// The Compress button: checks, asks for a password for an encrypted .osa archive (twice), queues the job in the
    /// tray process and shows the Jobs page. Returns the job's id, or null when nothing was started (a message says
    /// why). A ZIP file with Encrypt is refused before any work.
    /// </summary>
    public Guid? StartCompression()
    {
        var task = StartCompressionAsync();
        // The self-test and the headless tests run unattended: every question there is answered at once.
        return task.IsCompleted ? task.Result : null;
    }

    /// <summary><see cref="StartCompression"/>, awaited.</summary>
    internal async Task<Guid?> StartCompressionAsync()
    {
        if (_rows.Count == 0) { await Ui.InfoAsync("Add some files or folders first."); return null; }
        string output = (_output.Text ?? "").Trim();
        if (output.Length == 0) { await Ui.ErrorAsync("Choose where to save the archive."); return null; }
        bool zip = IsZip;
        if (zip && _encrypt.IsChecked == true) { await Ui.ErrorAsync(ZipNoEncryption); return null; }
        var s = Host.Settings.Current;
        if (s.General.Output == OutputLocation.Ask && !OutputEdited)
        {
            if (await Ui.PickSaveFileAsync("Save the archive as", Path.GetFileName(output), [zip ? new FileType("ZIP file", ["*.zip"]) : FileType.OsmiumArchive]) is not { } picked)
                return null;
            output = picked;
        }
        // A .zip name makes a ZIP file, anything else gets .osa as before.
        if (zip && !output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) output += ".zip";
        if (!zip && !output.EndsWith(".osa", StringComparison.OrdinalIgnoreCase) && !output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) output += ".osa";
        zip = JobManager.IsZip(output);
        if (zip && _encrypt.IsChecked == true) { await Ui.ErrorAsync(ZipNoEncryption); return null; }
        bool overwrite = false;
        if (File.Exists(output))
        {
            if (!await Ui.AskAsync($"{output} already exists. Replace it once the new archive is verified?", "Replace", "Cancel")) return null;
            overwrite = true;
        }
        string? password = null;
        if (!zip && _encrypt.IsChecked == true)
        {
            password = await PasswordDialog.AskAsync($"Password for {Path.GetFileName(output)}", confirm: true);
            if (password is null) return null;
        }
        var request = new JobRequest
        {
            Kind = JobKind.Compress, Inputs = [.. Paths], Output = output, Overwrite = overwrite, Origin = "compress-page",
            Profile = zip ? null : ProfileName, Password = password, Patches = zip ? [] : JobPatches(),
        };
        password = null;
        Guid id;
        try { id = await Host.Jobs.EnqueueAsync(request); }
        catch (HostUnavailableException e) { await Ui.ErrorAsync(e.Message); return null; }
        finally { request.Password = null; }
        // The list is handed over: the next Explorer verb starts a fresh one.
        _started = true;
        _analyzeCts?.Cancel();
        _rows.Clear();
        _patches.Clear();
        _analysis.Clear();

        UpdateOutputName();
        UpdateFacts();
        UpdateButtons();
        (TopLevel.GetTopLevel(this) as MainWindow ?? Host.Main)?.Navigate(PageNames.Jobs);
        return id;
    }

    // ------------------------------------------------------------------ pickers, paste and drop

    private async Task BrowseFilesAsync()
    {
        var files = await Ui.PickFilesAsync("Add files", [], multiple: true);
        if (files.Count > 0) AddPaths(files);
    }

    private async Task BrowseFolderAsync()
    {
        if (await Ui.PickFolderAsync("Add a folder") is { } folder) AddPaths([folder]);
    }

    private async Task BrowseOutputAsync()
    {
        string current = _output.Text ?? "";
        var picked = await Ui.PickSaveFileAsync("Save the archive as", Path.GetFileName(current),
            [IsZip ? new FileType("ZIP file", ["*.zip"]) : FileType.OsmiumArchive]);
        if (picked is null) return;
        _output.Text = picked;

    }

    /// <summary>Ctrl+V outside a text box adds the files and folders copied in Explorer.</summary>
    private async void OnPasteKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || !e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.Source is TextBox) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        e.Handled = true;
        IStorageItem[]? items;
        try { items = await clipboard.TryGetFilesAsync(); }
        catch (Exception x) when (x is InvalidOperationException or System.Runtime.InteropServices.COMException) { return; }
        var paths = items?.Select(i => i.TryGetLocalPath()).OfType<string>().Where(p => File.Exists(p) || Directory.Exists(p)).ToList() ?? [];
        if (paths.Count > 0) AddPaths(paths);
    }

    private static IReadOnlyList<string> PathsOf(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];

    /// <summary>Takes a drop when at least one of the paths is a file or folder that exists.</summary>
    public bool CanDrop(IReadOnlyList<string> paths) => paths.Any(p => File.Exists(p) || Directory.Exists(p));

    public void Drop(IReadOnlyList<string> paths)
    {
        _list.DropHighlight = false;
        AddPaths(paths);
    }

    /// <summary>The empty state's drop highlight (tests and the shell's drag).</summary>
    internal bool DropHighlight { get => _list.DropHighlight; set => _list.DropHighlight = value; }

    /// <summary>Files are listed that no compression has been started for: closing the window asks first.</summary>
    public bool HasUnsavedChanges => _rows.Count > 0 && !_started;

    public void Activated()
    {
        _ = LoadRulesAsync();
    }

    private async Task LoadRulesAsync()
    {
        if (!Host.Connected) return;
        try
        {
            _globalRules = RuleSet.Parse(await Host.Rules.LoadAsync(), RuleSet.LayerGlobal);
            RefreshPlans();
        }
        catch (Exception e) when (e is HostUnavailableException or System.Text.Json.JsonException or InvalidDataException) { }
    }

    // The host outlives the window: the page listens only while it is shown, so a closed window can be collected.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Host.Settings.Changed += OnSettingsChanged;
        OnSettingsChanged();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Host.Settings.Changed -= OnSettingsChanged;
        _analyzeCts?.Cancel();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Shows a file or folder selected in Explorer.</summary>
    private static void Reveal(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer) { Arguments = $"/select,\"{path}\"", UseShellExecute = false }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { AppLog.Warn("Explorer could not be opened: " + e.Message); }
    }
}

/// <summary>The profile: a ghost button that names the chosen profile and opens a menu of them (one checked). Its
/// automation name says which is chosen ("Profile: Balanced").</summary>
internal sealed class ProfileButton : Button
{
    private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center };
    private IReadOnlyList<string> _items = [];
    private string? _selected;

    public ProfileButton()
    {
        var chevron = new Osmium.Ui.Controls.Icon { Kind = "ChevronDown", Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
        chevron.Bind(Osmium.Ui.Controls.Icon.ForegroundProperty, this.GetResourceObservable(Tokens.TextSecondary));
        var row = new DockPanel { Children = { chevron, _text } };
        DockPanel.SetDock(chevron, Dock.Right);
        _text.Margin = new Thickness(0, 0, 12, 0);
        Content = row;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Click += (_, _) => Flyout?.ShowAt(this);
    }

    protected override Type StyleKeyOverride => typeof(Button);

    public IEnumerable<string> ItemsSource
    {
        get => _items;
        set
        {
            _items = value.ToList();
            var menu = new MenuFlyout();
            foreach (var name in _items)
            {
                var item = new MenuItem { Header = name, ToggleType = MenuItemToggleType.Radio, GroupName = "profile", IsChecked = name == _selected };
                item.Click += (_, _) => SelectedItem = name;
                menu.Items.Add(item);
            }
            Flyout = menu;
        }
    }

    public string? SelectedItem
    {
        get => _selected;
        set
        {
            if (value == _selected) return;
            _selected = value;
            _text.Text = value;
            AutomationProperties.SetName(this, "Profile: " + value);
            if (Flyout is MenuFlyout m)
                foreach (var item in m.Items.OfType<MenuItem>()) item.IsChecked = (string?)item.Header == value;
            SelectionChanged?.Invoke();
        }
    }

    public event Action? SelectionChanged;
}
