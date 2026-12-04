using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Osmium.Core.Archives;
using Osmium.Core.Container;
using Osmium.Core.Text;
using Osmium.Desktop.Archives;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Ui.Archives;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Pages;

/// <summary>
/// The Archives page: open any archive Osmium reads, browse its folders, search it, test it, extract all or a
/// selection (as jobs), open one file with a double-click, drag or copy files out, and recover files from a damaged
/// .osa. Every member here is part of what the shell, the host and the self-test call; each completes once the page
/// shows the result. Rules and limits live in Osmium.Desktop.Archives; this file composes the kit and wires them.
/// </summary>
[LayoutStrict]
public partial class ArchivesPage : UserControl, IFileDropTarget, IPage
{
    /// <summary>The page's lede, nothing open or not.</summary>
    public const string LedeText = "Open, test and extract archives. Every extracted file is checked against the checksum the archive stores, where it stores one.";

    private readonly OsmiumList _files;
    private readonly OsmiumTree _tree;
    private readonly PathBar _path;
    private readonly EmptyState _empty = new() { Glyph = "Archive" };
    private readonly Dictionary<ArchiveFolder, OsmiumTreeNode> _nodes = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<ArchiveFolder> _back = new(), _forward = new();
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private ShownArchive? _shown;
    private ArchiveFolder? _current;
    private FilterResult? _results;
    private CancellationTokenSource? _openCts, _searchCts, _prepareCts;
    private bool _syncing, _blocksShown, _narrow;
    private Prepared? _prepared;
    private Banner? _info;

    public ArchivesPage() : this(HostLink.Offline()) { }

    public ArchivesPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
        _files = this.FindControl<OsmiumList>("Files")!;
        _tree = this.FindControl<OsmiumTree>("Folders")!;
        _path = this.FindControl<PathBar>("Path")!;
        Header.Lede = LedeText;
        _tree.TreeName = "Folders in the archive";
        _files.ListName = "Files";
        _files.EmptyState = _empty;
        _files.RowText = r => [DisplayText.Escape(((ArchiveRow)r).Name)];
        _files.Columns = Columns(search: false, packed: false, method: true);
        _files.SortBy(_nameColumn!, descending: false);
        _files.SelectionChanged += (_, _) => UpdateSelection();
        _files.RowActivated += (_, r) => _ = ActivateAsync((ArchiveRow)r);
        _files.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        _files.AddHandler(PointerPressedEvent, OnListPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        _files.AddHandler(PointerMovedEvent, OnListPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        _files.AddHandler(PointerReleasedEvent, (_, _) => { _press = null; _buttonDown = false; }, RoutingStrategies.Tunnel, handledEventsToo: true);
        _tree.Expanding += (_, n) => FillNode(n);
        _tree.SelectionChanged += (_, _) => OnTreeSelection();
        _path.Navigate += (_, f) => EnterFolder(f);
        _empty.ActionClick += (_, _) => Browse();
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); _ = RunSearchAsync(); };
        Search.TextChanged += (_, _) =>
        {
            // TextChanged arrives after the text is set: a search for this very text already runs or is shown.
            if (_suppressSearch || (Search.Text ?? "") == _query) return;
            _searchTimer.Stop();
            _searchCts?.Cancel();
            _searchTimer.Start();
        };
        Search.AddHandler(KeyDownEvent, OnSearchKey, RoutingStrategies.Tunnel);
        OpenButton.Click += (_, _) => Browse();
        ExtractAllButton.Click += (_, _) => _ = ExtractAsync(selected: false);
        ExtractSelectedButton.Click += (_, _) => _ = ExtractAsync(selected: true);
        TestButton.Click += (_, _) => _ = TestAsync();
        MoreButton.Flyout = BuildMoreMenu();
        MoreGlyph.Bind(Icon.ForegroundProperty, this.GetResourceObservable(Tokens.Text));
        ArchiveGlyph.Bind(Icon.ForegroundProperty, this.GetResourceObservable(Tokens.TextSecondary));
        CancelOpen.Click += (_, _) => _openCts?.Cancel();
        PrepareCancel.Click += (_, _) => _prepareCts?.Cancel();
        ToggleBlocks.Click += (_, _) => ShowBlocks(!_blocksShown);
        CopyBlocks.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } c) await c.SetTextAsync(BlocksText.Text ?? "");
        };
        FoldersToggle.Click += (_, _) => { _tree.IsVisible = !_tree.IsVisible; UpdateTreeColumn(); };
        AddHandler(KeyDownEvent, OnPageKey, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetDropHighlight(false));
        AttachedToVisualTree += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window w) w.Activated += (_, _) => CheckChangedCopies();
        };
        ShowNothingOpen();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    // ------------------------------------------------------------------ test seams

    /// <summary>Tests and the self-test: answers password prompts instead of the host.</summary>
    internal static Func<string, string?>? PasswordOverride { get; set; }
    /// <summary>Tests and the self-test: receives job requests instead of the host.</summary>
    internal static Func<JobRequest, Task<Guid>>? EnqueueOverride { get; set; }
    /// <summary>Tests and the self-test: answers the Extract dialog (true: extract) instead of showing it.</summary>
    internal static Func<ExtractDialog, bool>? ExtractDialogOverride { get; set; }
    /// <summary>Tests and the self-test: receives the paths a drag would offer instead of starting it.</summary>
    internal static Action<IReadOnlyList<string>>? DragOverride { get; set; }
    /// <summary>Tests and the self-test: receives the paths a copy would put on the clipboard.</summary>
    internal static Action<IReadOnlyList<string>>? ClipboardOverride { get; set; }
    /// <summary>Tests and the self-test: the destination Recover files uses instead of asking.</summary>
    internal static Func<string, string?>? RecoverDestinationOverride { get; set; }
    /// <summary>Tests: the drag and copy limits.</summary>
    internal static (int Files, long Bytes) Limits { get; set; } = (DragLimits.MaxFiles, DragLimits.MaxBytes);
    /// <summary>Tests: the last Recover result and dialog.</summary>
    internal SalvageResult? LastRecovery { get; private set; }

    internal ShownArchive? Shown => _shown;
    internal ArchiveFolder? CurrentFolder => _current;
    internal OsmiumList FileList => _files;
    internal OsmiumTree FolderTree => _tree;
    internal PathBar PathBarControl => _path;
    internal string SelectionLine => SelectionText.Text ?? "";
    internal EmptyState Empty => _empty;
    internal IReadOnlyList<Banner> BannerList => Banners.Children.OfType<Banner>().ToList();
    internal FilterResult? SearchResults => _results;
    internal Task? SearchTask { get; private set; }
    internal TextBox SearchBox => Search;

    // ------------------------------------------------------------------ open

    /// <summary>Opens <paramref name="path"/> (starts loading it).</summary>
    public void OpenArchive(string path) => _ = OpenArchiveAsync(path);

    /// <summary>Asks for an archive to open.</summary>
    public async void Browse()
    {
        var types = new List<FileType> { new("Archives", ArchiveSources.Extensions.Select(e => "*" + e).ToList()), new("All files", ["*"]) };
        var picked = await Ui.PickFilesAsync("Open an archive", types, multiple: false);
        if (picked.Count > 0) await OpenArchiveAsync(picked[0]);
    }

    /// <summary>
    /// Opens <paramref name="path"/> on a worker with listing progress and Cancel; completes once the page shows the
    /// archive, or the error, or (after a cancelled prompt or Cancel) the page as it was.
    /// </summary>
    public async Task OpenArchiveAsync(string path)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ShowError("This is not a path Osmium can open.");
            return;
        }
        _openCts?.Cancel();
        var cts = _openCts = new CancellationTokenSource();
        ClearSearch();
        long length = 0;
        try { length = new FileInfo(full).Length; } catch (IOException) { } catch (UnauthorizedAccessException) { }
        bool encrypted = PeekProtection(full) is not null;
        ShowProgress(encrypted ? "Encrypted: password not yet checked · Checking the password…" : "Reading the file list", null);
        if (_shown is null)
        {
            ArchiveName.Text = DisplayText.Escape(System.IO.Path.GetFileName(full));
            ArchiveFolder.FullText = DisplayText.Message(System.IO.Path.GetDirectoryName(full) ?? "");
            _empty.Glyph = "Archive";
            _empty.Title = "Opening the archive"; // the name is in the summary, in UserText
            _empty.Hint = null;
            _empty.ActionText = null;
        }
        var listing = new Progress<long>(read =>
        {
            if (!ReferenceEquals(cts, _openCts)) return;
            ShowProgress($"Reading the file list · {Amounts.Size(read)} of {Amounts.Size(length)}", length > 0 ? Math.Clamp((double)read / length, 0, 1) : null);
        });
        long memory = MemoryLimit();
        AllowanceFactory open = (allow, password, ct) => ArchiveSources.Open(full, Options(allow, password, listing, memory), ct);
        var flow = new ArchiveOpenFlow(full, open, AskFromWorker, () => AskPasswordFromWorker(full), () => Rejected(full), memory);
        using var hold = Host.Linger?.Hold("archive open");
        OpenOutcome outcome;
        try { outcome = await Task.Run(() => flow.Run(cts.Token)); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            outcome = new OpenOutcome(null, null, new OpenBanner(BannerTone.Error, DisplayText.Message(e.Message)), false);
        }
        if (!ReferenceEquals(cts, _openCts))
        {
            outcome.Source?.Dispose(); // a newer open replaced this one
            return;
        }
        _openCts = null;
        if (outcome.Cancelled)
        {
            HideProgress();
            if (_shown is null) ShowNothingOpen();
            return;
        }
        if (outcome.Source is not { } source)
        {
            CloseArchive();
            var b = outcome.Banner!;
            ShowError(b.Text, b.OfferRecover ? full : null);
            return;
        }
        var allowances = flow.Tries.Count > 0 ? flow.Tries[^1] : OpenAllowances.None;
        ShownArchive shown;
        try
        {
            shown = new ShownArchive(source, outcome.Password, allowances, open, () => AskPasswordFromWorker(full), () => Rejected(full));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            source.Dispose();
            CloseArchive();
            ShowError(DisplayText.Message(e.Message));
            return;
        }
        CloseArchive();
        Show(shown);
    }

    private static ArchiveOpenOptions Options(OpenAllowances allow, Func<string?> password, IProgress<long>? listing, long memory) => new()
    {
        Password = password,
        ListingProgress = listing,
        AllowWeakProtection = allow.AllowWeakProtection,
        Limits = ImportLimits.Default with
        {
            MemoryBudgetBytes = allow.KdfMemoryLimit ?? memory,
            AllowLargeExpansion = allow.AllowLargeExpansion,
        },
    };

    private long MemoryLimit()
    {
        int mib = Host.Settings.Current.Performance.MemoryLimitMiB;
        return mib > 0 ? (long)mib << 20 : ImportLimits.Default.MemoryBudgetBytes;
    }

    /// <summary>For an .osa that says it is encrypted, the Details line before the password is checked
    /// ("Encrypted: password not yet checked (…)"); null otherwise.</summary>
    private static string? PeekProtection(string path)
    {
        if (!path.EndsWith(".osa", StringComparison.OrdinalIgnoreCase)) return null;
        try { return OsaReader.Peek(path) is { ClaimsEncryption: true } peek ? peek.ProtectionText : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return null; }
    }

    /// <summary>Asks a question from the worker on the UI thread and waits for the answer (No by default).</summary>
    private static bool AskFromWorker(OpenQuestion q) =>
        Dispatcher.UIThread.InvokeAsync(() => Ui.AskAsync(q.Text, q.Yes, q.No, q.Title)).GetAwaiter().GetResult();

    /// <summary>Asks for the password from the worker: the host's cache first, then its dialog, on the UI thread.</summary>
    private string? AskPasswordFromWorker(string archive)
    {
        if (PasswordOverride is { } answer) return answer(archive);
        return Dispatcher.UIThread.InvokeAsync(() => Host.AskPassword(archive)).GetAwaiter().GetResult();
    }

    private void Rejected(string archive) => Dispatcher.UIThread.Post(() => Host.ForgetPassword(archive));

    // ------------------------------------------------------------------ showing

    private void ShowNothingOpen()
    {
        Header.Spec = "ARCHIVES · " + string.Join(" · ", SpecFormats());
        Header.Lede = LedeText;
        Summary.IsVisible = false;
        BlocksCard.IsVisible = false;
        _tree.Roots = [];
        _nodes.Clear();
        _path.Clear();
        _files.ItemsSource = Array.Empty<ArchiveRow>();
        _current = null;
        _back.Clear();
        _forward.Clear();
        _empty.Glyph = "Archive";
        _empty.Title = "No archive open";
        _empty.Hint = "Drop an archive here, or choose Open. Osmium reads " + ReadableList() + ".";
        _empty.ActionText = "Open…";
        _empty.HighlightTitle = "Release to open";
        _files.ListName = "Files";
        _files.Columns = []; // no column headers over the invitation
        UpdateTreeColumn();
        UpdateActions();
        UpdateSelection();
    }

    /// <summary>".OSA · ZIP · 7Z · TAR · GZ · BZ2 · XZ · ZST" from the extensions Osmium reads.</summary>
    internal static IEnumerable<string> SpecFormats()
    {
        var seen = new List<string>();
        foreach (var ext in ArchiveSources.Extensions)
        {
            if (ext.StartsWith(".t", StringComparison.Ordinal) && ext != ".tar") continue; // .tgz, .tar.gz… are TAR
            string word = ext == ".osa" ? ".OSA" : ext.TrimStart('.').ToUpperInvariant();
            if (!seen.Contains(word)) seen.Add(word);
        }
        return seen;
    }

    /// <summary>".osa, ZIP, 7z, TAR and compressed files (.gz, .bz2, .xz, .zst)".</summary>
    internal static string ReadableList()
    {
        var ext = ArchiveSources.Extensions;
        var main = new List<string>();
        if (ext.Contains(".osa")) main.Add(".osa");
        if (ext.Contains(".zip")) main.Add("ZIP");
        if (ext.Contains(".7z")) main.Add("7z");
        if (ext.Contains(".tar")) main.Add("TAR");
        var single = new[] { ".gz", ".bz2", ".xz", ".zst" }.Where(ext.Contains).ToList();
        if (single.Count > 0) main.Add($"compressed files ({string.Join(", ", single)})");
        return main.Count <= 1 ? string.Concat(main) : string.Join(", ", main.Take(main.Count - 1)) + " and " + main[^1];
    }

    private void Show(ShownArchive shown)
    {
        _shown = shown;
        HideProgress();
        RemoveBanners(keepChanged: true);
        var t = shown.Tree;
        // Spec: ARCHIVE · ZIP · 1,204 FILES · 48.2 MB → 12.1 MB [· BALANCED]
        var spec = new List<string> { "Archive", shown.Kind == ArchiveKind.Osa ? ".osa" : shown.FormatName, Amounts.Files(t.FileTotal) };
        spec.Add(shown.TotalSize is { } total ? $"{Amounts.Size(total)} → {Amounts.Size(shown.FileLength)}" : Amounts.Size(shown.FileLength));
        if (shown.Profile is { Length: > 0 } profile) spec.Add(profile);
        Header.Spec = string.Join(" · ", spec);
        Header.Lede = null; // the browser is the page while an archive is open
        Summary.IsVisible = true;
        ArchiveName.Text = DisplayText.Escape(shown.Name);
        AutomationProperties.SetName(ArchiveName, shown.Name);
        ArchiveFolder.FullText = DisplayText.Message(System.IO.Path.GetDirectoryName(shown.Path) ?? "");
        FillTags(shown);
        FillSummary(shown);
        foreach (var w in shown.Warnings.Distinct())
            AddBanner(BannerKind.Warning, DisplayText.Message(w), "Test", () => _ = TestAsync());
        FillBlocks(shown);
        _nodes.Clear();
        var root = new OsmiumTreeNode(DisplayText.Escape(shown.Name), t.Root, "Archive");
        _nodes[t.Root] = root;
        AddPlaceholder(root, t.Root);
        _tree.Roots = [root];
        _tree.Expand(root);
        _back.Clear();
        _forward.Clear();
        _current = null;
        bool packed = shown.Items.Any(i => i.PackedSize is not null);
        _files.Columns = Columns(search: false, packed, method: !_narrowMethod);
        _packed = packed;
        EnterFolder(t.Root, history: false);
        UpdateTreeColumn();
        UpdateActions();
        CheckChangedCopies();
    }

    private bool _packed, _narrowMethod;

    private void FillTags(ShownArchive s)
    {
        Tags.Children.Clear();
        // ENCRYPTED only once the password is verified: an open source has checked it (an .osa file list) or will check it
        // before the first encrypted file is written; until a password worked, the Method tile says it is not checked yet.
        if (s.IsEncrypted && (s.Password is not null || s.Kind == ArchiveKind.Osa)) Tags.Children.Add(new Tag { Text = "Encrypted", Kind = TagKind.Neutral });
        if (s.Experimental) Tags.Children.Add(new Tag { Text = "Experimental", Kind = TagKind.Warning });
        if (s.NeedsNewerVersion) Tags.Children.Add(new Tag { Text = "Newer version needed", Kind = TagKind.Warning });
        if (s.Kind is ArchiveKind.Tar or ArchiveKind.GZip or ArchiveKind.BZip2 or ArchiveKind.Xz or ArchiveKind.Zstd && !StoresChecksums(s))
            Tags.Children.Add(new Tag { Text = "Not checked", Kind = TagKind.Warning });
    }

    /// <summary>TAR stores no checksums of file contents; the single-file formats store one for the whole stream.</summary>
    private static bool StoresChecksums(ShownArchive s) => s.Kind is not ArchiveKind.Tar;

    /// <summary>One line under the name: "11 files in 7 folders · 7.2 KB → 1.2 KB (17 %)", the ratio bar, "Balanced (ppmd)".
    /// The tiles of these facts are in Details… (More).</summary>
    private void FillSummary(ShownArchive s)
    {
        var f = ArchiveFacts.Of(s);
        SummaryCounts.Text = f.CountsLine;
        SummaryBar.Value = f.Bar ?? 0;
        SummaryBar.IsVisible = f.Bar is not null;
        AutomationProperties.SetName(SummaryBar, f.RatioText is { } r ? "Archive size: " + r + " of the original" : "Archive size");
        SummaryMethod.Text = f.MethodLine;
        SummaryLine.IsVisible = true;
        AutomationProperties.SetName(SummaryLine, f.CountsLine + " · " + f.MethodLine);
    }

    private void FillBlocks(ShownArchive s)
    {
        BlocksCard.IsVisible = false; // shown from More: it takes room the file list needs
        if (s.BlockLines is null) return;
        var text = new System.Text.StringBuilder();
        foreach (var d in s.Details) text.Append(d.Label).Append(": ").AppendLine(DisplayText.Escape(d.Value, DisplayText.MetadataMax));
        text.AppendLine();
        foreach (var l in s.BlockLines) text.AppendLine(l);
        if (s.PlanLog is { Count: > 0 } plan)
        {
            text.AppendLine().AppendLine("Planner log");
            foreach (var line in plan) text.AppendLine(line);
        }
        BlocksText.Text = text.ToString().TrimEnd();
        ShowBlocks(false);
    }

    private void ShowBlocks(bool show)
    {
        _blocksShown = show;
        BlocksCard.IsVisible = show && _shown?.BlockLines is not null;
        BlocksBox.IsVisible = show;
        CopyBlocks.IsVisible = show;
        ToggleBlocks.Content = show ? "Hide" : "Show";
        AutomationProperties.SetName(ToggleBlocks, show ? "Hide blocks and pipelines" : "Show blocks and pipelines");
    }

    private void ShowProgress(string text, double? fraction)
    {
        Summary.IsVisible = true;
        SummaryLine.IsVisible = false;
        Progress.IsVisible = true;
        ProgressText.Text = text;
        ProgressMeter.Value = fraction;
        if (_shown is null) Tags.Children.Clear();
    }

    private void HideProgress()
    {
        Progress.IsVisible = false;
        SummaryLine.IsVisible = _shown is not null;
        Summary.IsVisible = _shown is not null;
    }

    /// <summary>Closes the archive shown: forgets its password, closes its source, empties the page.</summary>
    internal void CloseArchive()
    {
        _prepareCts?.Cancel();
        _prepared = null;
        _readyText = null;
        _shown?.Dispose();
        _shown = null;
        RemoveBanners(keepChanged: true);
        ClearSearch();
        ShowNothingOpen();
    }

    // ------------------------------------------------------------------ banners

    private Banner AddBanner(BannerKind kind, string text, string? action = null, Action? onAction = null)
    {
        var b = new Banner { Kind = kind, Text = text, ActionText = action, Margin = new Thickness(0, 16, 0, 0) };
        if (onAction is not null) b.ActionClick += (_, _) => onAction();
        Banners.Children.Add(b);
        return b;
    }

    private void RemoveBanners(bool keepChanged)
    {
        foreach (var b in Banners.Children.OfType<Banner>().ToList())
            if (!keepChanged || !ReferenceEquals(b, _changedBanner)) Banners.Children.Remove(b);
        _info = null;
    }

    private void ShowError(string text, string? recoverPath = null)
    {
        if (recoverPath is not null) AddBanner(BannerKind.Error, text, "Recover files…", () => _ = RecoverAsync(recoverPath));
        else AddBanner(BannerKind.Error, text);
    }

    /// <summary>One information banner at a time (the latest replaces the one before).</summary>
    private void ShowInfo(string text, string? action = null, Action? onAction = null)
    {
        if (_info is not null) Banners.Children.Remove(_info);
        _info = AddBanner(BannerKind.Info, text, action, onAction);
    }

    // ------------------------------------------------------------------ columns

    private OsmiumListColumn<ArchiveRow>? _nameColumn, _sizeColumn;

    private List<OsmiumListColumn> Columns(bool search, bool packed, bool method)
    {
        // The kit reverses a comparison for a descending sort; folders stay first in both directions.
        int Folders(ArchiveRow a, ArchiveRow b) => _files.SortDescending ? -RowOrder.FoldersFirst(a, b) : RowOrder.FoldersFirst(a, b);
        Comparison<ArchiveRow> By(RowSort sort) => (a, b) =>
        {
            int f = Folders(a, b);
            return f != 0 ? f : RowOrder.Compare(a, b, sort, TypeOf);
        };
        _nameColumn ??= new OsmiumListColumn<ArchiveRow>("Name", r => DisplayText.Escape(r.Name), By(RowSort.Name), ColumnClass.Flex, cell: NameCell);
        _sizeColumn ??= new OsmiumListColumn<ArchiveRow>("Size", r => r.Size is { } s ? Amounts.Size(s) : "", By(RowSort.Size), ColumnClass.Number, 88);
        _packedColumn ??= new OsmiumListColumn<ArchiveRow>("Packed", r => r.PackedSize is { } s ? Amounts.Size(s) : "", By(RowSort.Packed), ColumnClass.Number, 88);
        _modifiedColumn ??= new OsmiumListColumn<ArchiveRow>("Modified", r => Osmium.Core.Text.DateText.Local(r.ModifiedUtc),
            By(RowSort.Modified), ColumnClass.Text, 152);
        _typeColumn ??= new OsmiumListColumn<ArchiveRow>("Type", TypeOf, By(RowSort.Type), ColumnClass.Text, 104);
        _methodColumn ??= new OsmiumListColumn<ArchiveRow>("Method", r => r.Method is { } m ? DisplayText.Escape(m) : "", By(RowSort.Method), ColumnClass.Text, 128);
        _folderColumn ??= new OsmiumListColumn<ArchiveRow>("Folder", r => r.Parent.IsUnsafe ? ArchiveTree.UnsafeFolderName : DisplayText.Escape(r.Parent.Path),
            (a, b) => NaturalOrder.Instance.Compare(a.Parent.Path, b.Parent.Path), ColumnClass.Text, 160);
        var list = new List<OsmiumListColumn> { _nameColumn };
        if (search) list.Add(_folderColumn);
        list.Add(_sizeColumn);
        if (packed && !search) list.Add(_packedColumn);
        if (!search) list.Add(_modifiedColumn);
        // Below 1100 DIPs the Packed column takes the Type column's room, so the names keep theirs.
        if (!search && !(packed && !method)) list.Add(_typeColumn);
        if (method && !search) list.Add(_methodColumn);
        return list;
    }

    private OsmiumListColumn<ArchiveRow>? _packedColumn, _modifiedColumn, _typeColumn, _methodColumn, _folderColumn;

    private static string TypeOf(ArchiveRow r) => r.IsFolder ? "Folder" : r.UnsafeReason is not null ? "Not extracted" : ShellTypes.NameOf(r.Extension);

    private Control NameCell(ArchiveRow r)
    {
        var glyph = new Icon { Kind = r.IsFolder ? "Folder" : "File", Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        glyph.Bind(Icon.ForegroundProperty, this.GetResourceObservable(r.IsFolder ? Tokens.AccentInk : Tokens.TextSecondary));
        string name = DisplayText.Escape(r.Name);
        var text = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis, Classes = { "user" } };
        if (r.UnsafeReason is { } why) ToolTip.SetTip(text, $"Osmium does not extract this entry: its name is {why}.");
        var panel = new DockPanel { Children = { glyph, text } };
        DockPanel.SetDock(glyph, Dock.Left);
        AutomationProperties.SetName(panel, name);
        return panel;
    }

    // ------------------------------------------------------------------ folders

    private static void AddPlaceholder(OsmiumTreeNode node, ArchiveFolder folder)
    {
        node.Children.Clear();
        if (folder.HasFolders) node.Children.Add(new OsmiumTreeNode("…", null, null));
    }

    /// <summary>Makes a folder node's children the first time it expands (lazy: a node per folder only once seen).</summary>
    private void FillNode(OsmiumTreeNode node)
    {
        if (node.Value is not ArchiveFolder folder) return;
        if (node.Children.Count != 1 || node.Children[0].Value is not null) return;
        node.Children.Clear();
        foreach (var f in folder.Folders.OrderBy(f => f.IsUnsafe ? 0 : 1).ThenBy(f => f.Name, NaturalOrder.Instance))
        {
            var child = new OsmiumTreeNode(DisplayText.Escape(f.Name), f, f.IsUnsafe ? "Warning" : "Folder");
            AddPlaceholder(child, f);
            _nodes[f] = child;
            node.Children.Add(child);
        }
    }

    /// <summary>The tree node of <paramref name="folder"/>, making its ancestors' children on the way.</summary>
    private OsmiumTreeNode? NodeOf(ArchiveFolder folder)
    {
        if (_nodes.TryGetValue(folder, out var known)) return known;
        if (folder.Parent is null || NodeOf(folder.Parent) is not { } parent) return null;
        FillNode(parent);
        return _nodes.GetValueOrDefault(folder);
    }

    private void OnTreeSelection()
    {
        if (_syncing || _tree.SelectedNode?.Value is not ArchiveFolder f || ReferenceEquals(f, _current)) return;
        EnterFolder(f);
    }

    /// <summary>Shows <paramref name="folder"/>'s rows; the tree, the path bar and the history follow.</summary>
    internal void EnterFolder(ArchiveFolder folder, bool history = true, ArchiveRow? select = null, int? selectIndex = null)
    {
        if (_shown is null) return;
        if (_results is not null) ClearSearch(restore: false);
        if (history && _current is not null && !ReferenceEquals(_current, folder))
        {
            _back.Push(_current);
            _forward.Clear();
        }
        _current = folder;
        var rows = _shown.Tree.List(folder);
        _files.ListName = "Files in " + (folder.Parent is null ? DisplayText.Escape(_shown.Name) : DisplayText.Escape(folder.Name));
        _files.Columns = Columns(search: false, _packed, method: !_narrowMethod);
        _files.ItemsSource = rows;
        _empty.Glyph = "Folder";
        _empty.Title = "This folder is empty";
        _empty.Hint = null;
        _empty.ActionText = null;
        _path.Show(_shown.Name, _shown.Tree.Root, folder);
        _syncing = true;
        try
        {
            var node = NodeOf(folder);
            if (node is not null && !ReferenceEquals(_tree.SelectedNode, node)) _tree.SelectedNode = node;
        }
        finally { _syncing = false; }
        if (selectIndex is { } index)
            _files.SelectedItem = _files.Rows.Cast<ArchiveRow>().FirstOrDefault(r => r.Item?.Index == index);
        else if (select?.Folder is { } sf)
            _files.SelectedItem = _files.Rows.Cast<ArchiveRow>().FirstOrDefault(r => ReferenceEquals(r.Folder, sf));
        if (_files.SelectedItem is { } chosen) _files.Inner.ScrollIntoView(chosen);
        UpdateSelection();
        UpdateActions();
    }

    internal void GoUp()
    {
        if (_current?.Parent is { } p) EnterFolder(p, select: ArchiveRow.ForFolder(_current));
    }

    internal void GoBack()
    {
        if (_current is null || !_back.TryPop(out var f)) return;
        _forward.Push(_current);
        EnterFolder(f, history: false);
    }

    internal void GoForward()
    {
        if (_current is null || !_forward.TryPop(out var f)) return;
        _back.Push(_current);
        EnterFolder(f, history: false);
    }

    private IReadOnlyList<ArchiveRow> SelectedRows() => _files.SelectedItems.Cast<ArchiveRow>().ToList();

    private void UpdateSelection()
    {
        if (_preparing) return;
        if (_shown is null)
        {
            SelectionText.Text = "";
            return;
        }
        var selected = SelectedRows();
        // The line about prepared files belongs to the selection it was made for.
        if (_readyText is not null && _readyFor != _shown.Path + "|" + SelectionKey(selected)) _readyText = null;
        string here = _results is { } r
            ? (r.More > 0
                ? $"{r.Rows.Count.ToString("N0", CultureInfo.InvariantCulture)} matches shown, and {r.More.ToString("N0", CultureInfo.InvariantCulture)} more. Narrow the search to see them."
                : Amounts.Count(r.Rows.Count, "match", "matches"))
            : Amounts.Count(_files.Rows.Count, "item", "items") + " in this folder";
        string text = selected.Count == 0 ? here : SelectionSummary.Of(selected).Text + " · " + here;
        if (_readyText is not null) text = _readyText;
        SelectionText.Text = text;
        AutomationProperties.SetName(SelectionText, text);
        ExtractSelectedButton.IsEnabled = selected.Count > 0;
    }

    private void UpdateActions()
    {
        bool open = _shown is not null;
        ExtractAllButton.IsEnabled = open;
        TestButton.IsEnabled = open;
        ExtractSelectedButton.IsEnabled = open && _files.SelectedItems.Count > 0;
        if (MoreButton.Flyout is MenuFlyout m)
            foreach (var item in m.Items.OfType<MenuItem>())
                item.IsVisible = item.Tag switch
                {
                    "osa" => open && IsOsa(_shown!.Path),
                    "plan" => open && _shown!.PlanLog is { Count: > 0 },
                    "open" => open,
                    _ => true,
                };
        Search.IsEnabled = open;
    }

    private MenuFlyout BuildMoreMenu()
    {
        var menu = new MenuFlyout();
        MenuItem Item(string text, string tag, Action click)
        {
            var i = new MenuItem { Header = text, Tag = tag };
            i.Click += (_, _) => click();
            menu.Items.Add(i);
            return i;
        }
        Item("Details…", "open", () => { if (_shown is { } s) _ = ShowDetailsAsync(s); });
        Item("Recover files…", "osa", () => { if (_shown is { } s) _ = RecoverAsync(s.Path); });
        Item("Show blocks and pipelines", "osa", () => { ShowBlocks(true); BlocksCard.BringIntoView(); });
        Item("Planner log", "plan", () => { ShowBlocks(true); BlocksCard.BringIntoView(); });
        Item("Copy file list", "open", () => _ = CopyListAsync());
        Item("Close archive", "open", CloseArchive);
        return menu;
    }

    private static Task ShowDetailsAsync(ShownArchive s) => Ui.Unattended is null ? new ArchiveDetailsDialog(s).ShowModalAsync() : Task.CompletedTask;

    private async Task CopyListAsync()
    {
        if (_shown is null || TopLevel.GetTopLevel(this)?.Clipboard is not { } c) return;
        var lines = _shown.Items.Where(i => !i.IsDirectory).Select(i => DisplayText.Escape(_shown.Tree.DisplayPath(i)) + "\t" + (i.Size?.ToString(CultureInfo.InvariantCulture) ?? ""));
        await c.SetTextAsync(string.Join(Environment.NewLine, lines));
    }

    internal static bool IsOsa(string path)
    {
        if (path.EndsWith(".osa", StringComparison.OrdinalIgnoreCase)) return true;
        try { return ArchiveSources.Detect(path) == ArchiveKind.Osa; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    // ------------------------------------------------------------------ width

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        // Thresholds by the window's client width (the page plus the rail), as the layout rules state them.
        double client = TopLevel.GetTopLevel(this)?.ClientSize.Width ?? e.NewSize.Width;
        bool narrow = client < 1000, narrowMethod = client < 1100;
        if (narrow != _narrow)
        {
            _narrow = narrow;
            _tree.IsVisible = !narrow;
            FoldersToggle.IsVisible = narrow;
            UpdateTreeColumn();
        }
        if (narrowMethod != _narrowMethod)
        {
            _narrowMethod = narrowMethod;
            if (_results is null && _shown is not null) _files.Columns = Columns(search: false, _packed, method: !narrowMethod);
        }
    }

    private void UpdateTreeColumn()
    {
        bool shown = _tree.IsVisible && _shown is not null;
        BrowserGrid.ColumnDefinitions[0].Width = shown ? new GridLength(240) : new GridLength(0);
        BrowserGrid.ColumnDefinitions[1].Width = shown ? new GridLength(8) : new GridLength(0);
        Splitter.IsVisible = shown;
        Divider.IsVisible = shown;
        _tree.MinWidth = shown ? 180 : 0;
        AutomationProperties.SetName(FoldersToggle, shown ? "Hide the folders" : "Show the folders");
    }

    // ------------------------------------------------------------------ search

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Search.Text is { Length: > 0 })
        {
            Search.Text = "";
            ClearSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            _searchTimer.Stop();
            _ = RunSearchAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            _files.Inner.Focus();
            e.Handled = true;
        }
    }

    /// <summary>Searches for the box's text now (tests; typing waits 200 ms after the last key).</summary>
    internal Task SearchNowAsync(string text)
    {
        Search.Text = text;
        _searchTimer.Stop();
        return RunSearchAsync();
    }

    private async Task RunSearchAsync()
    {
        _searchCts?.Cancel();
        string query = Search.Text ?? "";
        _query = query;
        if (_shown is not { } shown) return;
        if (query.Trim().Length == 0)
        {
            ClearSearch();
            return;
        }
        var cts = _searchCts = new CancellationTokenSource();
        FilterResult result;
        try
        {
            var task = Task.Run(() => ItemFilter.Run(shown.Tree, query, cts.Token), cts.Token);
            SearchTask = task;
            result = await task;
        }
        catch (OperationCanceledException) { return; }
        if (!ReferenceEquals(cts, _searchCts) || !ReferenceEquals(shown, _shown)) return;
        _results = result;
        _files.Columns = Columns(search: true, _packed, method: false);
        _files.ItemsSource = result.Rows;
        _files.ListName = "Search results for " + DisplayText.Escape(query.Trim());
        _empty.Glyph = "Search";
        _empty.Title = $"Nothing matches '{DisplayText.Escape(query.Trim())}'";
        _empty.Hint = "Search looks at every name in the archive. Press Esc to clear.";
        _empty.ActionText = null;
        UpdateSelection();
    }

    private void ClearSearch(bool restore = true)
    {
        _searchCts?.Cancel();
        _searchTimer.Stop();
        bool had = _results is not null;
        _results = null;
        _query = "";
        if (had && restore && _current is not null) EnterFolder(_current, history: false);
        if (!restore && Search.Text is { Length: > 0 })
        {
            _suppressSearch = true;
            Search.Text = "";
            _suppressSearch = false;
            _searchTimer.Stop();
        }
    }

    private bool _suppressSearch;
    private string _query = "";

    // ------------------------------------------------------------------ keys

    private void OnPageKey(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (ctrl && e.Key == Key.F) { Search.Focus(); Search.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.F5 && _shown is { } s) { _ = OpenArchiveAsync(s.Path); e.Handled = true; }
        else if (alt && e.Key == Key.Up) { GoUp(); e.Handled = true; }
        else if (alt && e.Key == Key.Left) { GoBack(); e.Handled = true; }
        else if (alt && e.Key == Key.Right) { GoForward(); e.Handled = true; }
        else if (e.Key == Key.Escape && _prepareCts is { } p) { p.Cancel(); e.Handled = true; }
    }

    private void OnListKey(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.C)
        {
            // On this page Ctrl+C copies the files themselves, never the rows' text.
            e.Handled = true;
            _ = CopyFilesAsync();
        }
        else if (e.Key == Key.Back) { GoUp(); e.Handled = true; }
        else if (e.Key == Key.Escape && _results is not null) { Search.Text = ""; ClearSearch(); e.Handled = true; }
    }

    // ------------------------------------------------------------------ activation and open a file

    internal async Task ActivateAsync(ArchiveRow row)
    {
        if (row.Folder is { } f)
        {
            EnterFolder(f);
            return;
        }
        if (_results is not null)
        {
            // A search result: show it in its folder, selected.
            EnterFolder(row.Parent, selectIndex: row.Item!.Index);
            return;
        }
        await OpenFileAsync(row);
    }

    /// <summary>
    /// Opens one file: asks first for programs and scripts, extracts exactly that entry by index into a fresh operation
    /// folder behind the progress dialog, and launches only the path the extractor wrote, once it passes the checks.
    /// </summary>
    internal async Task OpenFileAsync(ArchiveRow row)
    {
        if (_shown is not { } shown || row.Item is not { } item) return;
        var session = ArchiveTemp.Session;
        string name = DisplayText.Escape(row.Name);
        string ext = OpenSafety.FinalExtension(row.Name);
        if (OpenSafety.NeedsWarning(row.Name) || ShellLaunch.IsDangerous(ext))
        {
            bool go = await Ui.AskAsync($"'{name}' from {DisplayText.Escape(shown.Name)} is a program or a file that can run code. Programs from archives can harm your PC. Open it anyway?",
                "Open anyway", "Cancel");
            if (!go) return;
        }
        string op = session.NewOperationFolder();
        var request = OpenRequest.For(shown.Tree, item.Index, op, out var refused);
        if (request is null)
        {
            session.RemoveOperation(op);
            ShowError(refused!);
            return;
        }
        if (shown.IsEncrypted && !ArchiveTemp.EncryptedNoticeShown)
        {
            ArchiveTemp.EncryptedNoticeShown = true;
            await Ui.InfoAsync($"Files you open from an encrypted archive are decrypted into {session.Root}. Osmium deletes them when it exits, unless you change them.");
        }
        var dialog = new OperationDialog("Opening · " + shown.FormatName, name);
        var progress = new Progress<ExtractProgress>(p => dialog.Report(
            p.CheckingPassword ? (p.CheckTotal > 0 ? (double)p.CheckDone / p.CheckTotal : null)
            : p.BytesTotal > 0 ? (double)p.BytesDone / p.BytesTotal : null,
            p.CheckingPassword ? "Checking the password"
            : p.BytesTotal > 0 ? $"{Amounts.Size(p.BytesDone)} of {Amounts.Size(p.BytesTotal)}" : $"{Amounts.Size(p.BytesDone)} read so far"));
        using var hold = Host.Linger?.Hold("open a file");
        var shownDialog = Ui.Unattended is null ? dialog.ShowModalAsync() : Task.CompletedTask;
        string? path = null, reason = null;
        RetryOutcome<ArchiveExtractResult>? outcome = null;
        try
        {
            var limits = (ImportLimits?)null;
            while (true)
            {
                try
                {
                    var req = limits is null ? request.Request : request.Request with { Limits = limits };
                    outcome = await shown.RunAsync((s, ct) => s.Extract(op, req, progress, ct), [item.Index], dialog.Token);
                    break;
                }
                catch (ExpansionLimitException e)
                {
                    dialog.Hide();
                    if (!await ExpansionPrompt.AskAsync(shown.Name, e, "Extract it anyway?", "Extract anyway")) break;
                    limits = ImportLimits.Default with { AllowLargeExpansion = true, MemoryBudgetBytes = MemoryLimit() };
                    if (Ui.Unattended is null) dialog.Show();
                }
            }
            if (outcome is { Status: RetryStatus.Done, Value: { } result })
            {
                path = request.PathToOpen(result, out reason);
                if (path is not null) session.Record(op, [path], shown.Path, shown.IsEncrypted);
            }
            else if (outcome is { } o) reason = o.Status == RetryStatus.Cancelled ? null : o.Message;
        }
        catch (OperationCanceledException) { reason = null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            reason = DisplayText.Message(e.Message);
        }
        finally
        {
            dialog.Finish();
            await shownDialog;
        }
        if (outcome?.Status == RetryStatus.Changed) { ArchiveChanged(); session.RemoveOperation(op); return; }
        if (path is null)
        {
            session.RemoveOperation(op);
            if (reason is not null) ShowError(reason);
            return;
        }
        // Right before the launch: still a regular file inside its operation folder.
        if (!TempSession.IsRegularFileInside(op, path))
        {
            ShowError("The extracted file is no longer where Osmium put it. Nothing was opened.");
            return;
        }
        if (ShellLaunch.Open(path) is { } failed) ShowError(failed);
        CheckChangedCopies();
    }

    private void ArchiveChanged() =>
        ShowInfo(RetryOutcome<int>.ArchiveChangedText + ". Reload it to see it as it is now.", "Reload", () => { if (_shown is { } s) _ = OpenArchiveAsync(s.Path); });

    /// <summary>
    /// Changed copies (files opened from archives and changed since): one banner for all of them, with "Show…" (a dialog
    /// listing each, with Show in folder and Save copies…). A copy saved here stays quiet until it changes again.
    /// </summary>
    internal void CheckChangedCopies()
    {
        if (!ArchiveTemp.Started) return;
        IReadOnlyList<ChangedFile> changed;
        try { changed = ArchiveTemp.Session.Changed().Where(c => !_saved.Contains(Stamp(c))).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        _changed = changed;
        if (changed.Count == 0)
        {
            if (_changedBanner is not null) Banners.Children.Remove(_changedBanner);
            _changedBanner = null;
            return;
        }
        string text = ChangedCopies.Message(changed);
        if (_changedBanner is null)
        {
            _changedBanner = AddBanner(BannerKind.Info, text, "Show…", () => _ = ShowChangedAsync());
            Banners.Children.Remove(_changedBanner);
            Banners.Children.Insert(0, _changedBanner);
        }
        else _changedBanner.Text = text;
    }

    private IReadOnlyList<ChangedFile> _changed = [];
    private Banner? _changedBanner;
    private readonly HashSet<string> _saved = new(StringComparer.OrdinalIgnoreCase);

    private static string Stamp(ChangedFile c)
    {
        try { var i = new FileInfo(c.Path); return c.Path + "|" + i.Length + "|" + i.LastWriteTimeUtc.Ticks; }
        catch (IOException) { return c.Path; }
    }

    internal IReadOnlyList<ChangedFile> ChangedShown => _changed;

    private async Task ShowChangedAsync()
    {
        var changed = _changed;
        if (changed.Count == 0) return;
        var dialog = new ChangedCopiesDialog(changed, () => SaveCopiesAsync(changed));
        if (Ui.Unattended is null) await dialog.ShowModalAsync();
    }

    /// <summary>Saves every changed copy into a folder the user picks; then they need no banner until changed again.</summary>
    internal async Task SaveCopiesAsync(IReadOnlyList<ChangedFile> changed, string? folder = null)
    {
        folder ??= await Ui.PickFolderAsync("Save the changed copies to");
        if (folder is null) return;
        IReadOnlyList<string> failed;
        try { ChangedCopies.SaveAll(changed, folder, out failed); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowError("The copies could not be saved: " + DisplayText.Message(e.Message));
            return;
        }
        foreach (var c in changed.Where(c => !failed.Contains(c.Name))) _saved.Add(Stamp(c));
        if (failed.Count > 0) ShowError("These copies could not be saved: " + DisplayText.Escape(string.Join(", ", failed)));
        CheckChangedCopies();
    }

    /// <summary>The page is shown: changed copies may need a banner, and kept files from an earlier run are told.</summary>
    public void Activated() => CheckChangedCopies();

    /// <summary>Tells about files kept by the tray process's cleanup (the host passes its result on).</summary>
    public void ShowKept(CleanupResult result)
    {
        if (result.Message() is not { Length: > 0 } text) return;
        string? folder = result.Kept.FirstOrDefault(k => k.Moved)?.Path is { } p ? System.IO.Path.GetDirectoryName(p) : null;
        ShowInfo(text, folder is null ? null : "Show folder", folder is null ? null : () => ShellLaunch.Open(System.IO.Path.GetDirectoryName(folder)!));
    }

    // ------------------------------------------------------------------ drag and copy

    private sealed record Prepared(string Key, IReadOnlyList<string> Paths, long Bytes, int Files, string Folder);

    private PointerPressedEventArgs? _press;
    private Point _pressAt;
    private bool _preparing;
    private string? _readyText;
    private string? _readyFor;

    private void OnListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(_files).Properties.IsLeftButtonPressed) { _press = e; _pressAt = e.GetPosition(_files); _buttonDown = true; }
    }

    private void OnListPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_press is null || !e.GetCurrentPoint(_files).Properties.IsLeftButtonPressed) return;
        var at = e.GetPosition(_files);
        if (Math.Abs(at.X - _pressAt.X) < 6 && Math.Abs(at.Y - _pressAt.Y) < 6) return;
        if (_pressAt.Y < 30) return; // the header
        var press = _press;
        _press = null;
        _ = DragAsync(press);
    }

    private string SelectionKey(IReadOnlyList<ArchiveRow> rows) =>
        string.Join(',', rows.Select(r => r.Folder is { } f ? "d:" + f.Path : "f:" + r.Item!.Index).Order(StringComparer.Ordinal));

    /// <summary>Drags the selection out: prepared files at once, otherwise prepared first without a modal dialog.</summary>
    internal async Task DragAsync(PointerPressedEventArgs? press)
    {
        var files = await PrepareAsync("drag");
        if (files is null) return;
        if (DragOverride is { } record) { record(files); return; }
        if (press is null || !_buttonStillDown)
        {
            ReadyText(files);
            return;
        }
        var data = await TransferOf(files);
        if (data is null) { ReadyText(files); return; }
        using var hold = Host.Linger?.Hold("drag");
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy); }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException) { ReadyText(files); }
    }

    private bool _buttonStillDown => _buttonDown;
    private bool _buttonDown;

    private void ReadyText(IReadOnlyList<string> files)
    {
        var p = _prepared;
        _readyText = $"Ready: {Amounts.Files(p?.Files ?? files.Count)} ({Amounts.Size(p?.Bytes ?? 0)}). Drag them again, or press Ctrl+C.";
        _readyFor = p?.Key;
        UpdateSelection();
    }

    /// <summary>Copies the selected files: the same preparation, then the clipboard holds them as files.</summary>
    internal async Task CopyFilesAsync()
    {
        var files = await PrepareAsync("copy");
        if (files is null) return;
        if (ClipboardOverride is { } record) record(files);
        else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && await TransferOf(files) is { } data)
            await clipboard.SetDataAsync(data);
        else return;
        _readyText = $"Copied {Amounts.Files(_prepared?.Files ?? files.Count)}. They can be pasted until Osmium exits.";
        _readyFor = _prepared?.Key;
        UpdateSelection();
    }

    private async Task<DataTransfer?> TransferOf(IReadOnlyList<string> paths)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return null;
        var data = new DataTransfer();
        foreach (var p in paths)
        {
            IStorageItem? item = Directory.Exists(p) ? await storage.TryGetFolderFromPathAsync(p) : await storage.TryGetFileFromPathAsync(p);
            if (item is not null) data.Add(DataTransferItem.CreateFile(item));
        }
        return data;
    }

    /// <summary>
    /// Extracts the selection by index into a fresh operation folder (or reuses this exact selection when prepared before
    /// and unchanged), with progress in the selection bar and Esc to cancel; returns the top-level paths to hand out, or
    /// null (refused by the limits, cancelled, failed: a banner says why, and nothing is handed out).
    /// </summary>
    private async Task<IReadOnlyList<string>?> PrepareAsync(string why)
    {
        if (_shown is not { } shown || _current is null || _preparing) return null;
        var rows = SelectedRows();
        if (rows.Count == 0) return null;
        var summary = SelectionSummary.Of(rows);
        if (DragLimits.Check(summary, Limits.Files, Limits.Bytes) is { } refused)
        {
            if (refused == DragLimits.TooLarge) ShowInfo(refused, "Extract selected…", () => _ = ExtractAsync(selected: true));
            else ShowInfo(refused);
            return null;
        }
        string key = shown.Path + "|" + SelectionKey(rows);
        if (_prepared is { } p && p.Key == key && p.Paths.All(Exists) && ArchiveTemp.Session.Changed().All(c => !p.Paths.Any(x => c.Path.StartsWith(x, StringComparison.OrdinalIgnoreCase))))
            return p.Paths;
        var session = ArchiveTemp.Session;
        string op = session.NewOperationFolder();
        var request = HandOutRequest.For(shown.Tree, rows, _current, op);
        var cts = _prepareCts = new CancellationTokenSource();
        _preparing = true;
        _readyText = null;
        SelectionText.Text = $"Preparing {Amounts.Files(summary.Files)}…";
        PrepareMeter.IsVisible = true;
        PrepareMeter.Value = null;
        PrepareCancel.IsVisible = true;
        var progress = new Progress<ExtractProgress>(pr => PrepareMeter.Value = pr.BytesTotal > 0 ? (double)pr.BytesDone / pr.BytesTotal : null);
        using var hold = Host.Linger?.Hold(why);
        IReadOnlyList<string>? paths = null;
        RetryOutcome<ArchiveExtractResult>? outcome = null;
        try
        {
            ImportLimits? limits = null;
            while (true)
            {
                try
                {
                    var req = limits is null ? request.Request : request.Request with { Limits = limits };
                    outcome = await shown.RunAsync((s, ct) => s.Extract(op, req, progress, ct), request.Indices, cts.Token);
                    break;
                }
                catch (ExpansionLimitException e)
                {
                    if (!await ExpansionPrompt.AskAsync(shown.Name, e, "Extract it anyway?", "Extract anyway")) break;
                    limits = ImportLimits.Default with { AllowLargeExpansion = true, MemoryBudgetBytes = MemoryLimit() };
                }
            }
            if (outcome is { Status: RetryStatus.Done, Value: { } result })
            {
                var top = request.TopLevel(result);
                var written = result.Written.Where(w => request.Indices.Contains(w.Index) && TempSession.IsRegularFileInside(op, w.Path)).Select(w => w.Path).ToList();
                if (top.Count > 0)
                {
                    session.Record(op, written, shown.Path, shown.IsEncrypted);
                    paths = top;
                    _prepared = new Prepared(key, top, summary.Bytes ?? 0, written.Count, op);
                }
                if (result.LeftOut > 0) ShowInfo($"{Amounts.Files(result.LeftOut)} could not be prepared: " + DisplayText.Message(result.Errors.FirstOrDefault() ?? "see Test for details."));
            }
            else if (outcome is { Status: RetryStatus.Changed }) ArchiveChanged();
            else if (outcome is { Status: RetryStatus.WrongPassword } w) ShowError(w.Message!);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            ShowError(DisplayText.Message(e.Message));
        }
        finally
        {
            _preparing = false;
            _prepareCts = null;
            PrepareMeter.IsVisible = false;
            PrepareCancel.IsVisible = false;
            if (paths is null) session.RemoveOperation(op);
            UpdateSelection();
        }
        return paths;

        static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);
    }

    // ------------------------------------------------------------------ jobs

    /// <summary>Extract all or the selection as a job (after the Extract dialog), then the Jobs page.</summary>
    internal async Task<JobRequest?> ExtractAsync(bool selected)
    {
        if (_shown is not { } shown) return null;
        var rows = selected ? SelectedRows() : [];
        if (selected && rows.Count == 0) return null;
        string summary = selected ? SelectionSummary.Of(rows).Text.Replace(" selected", "", StringComparison.Ordinal)
            : Amounts.Files(shown.Tree.FileTotal) + (shown.TotalSize is { } t ? ", " + Amounts.Size(t) : "");
        string folder = System.IO.Path.GetDirectoryName(shown.Path) ?? "";
        var dialog = new ExtractDialog(shown.Path, folder, summary, subfolder: !selected);
        if (ExtractDialogOverride is { } answer) { if (!answer(dialog)) return null; }
        else
        {
            await dialog.ShowModalAsync();
            if (!dialog.Accepted) return null;
        }
        if (dialog.Destination.Length == 0) return null;
        var request = new JobRequest
        {
            Kind = JobKind.Extract,
            Inputs = [shown.Path],
            Output = dialog.Output,
            Password = shown.Kind == ArchiveKind.Osa ? null : shown.Password,
            Overwrite = dialog.Replace,
        };
        if (selected)
        {
            request.Include = IncludePaths(shown, rows);
            if (_current is { Path.Length: > 0, IsUnsafe: false } here && _results is null) request.IncludeBase = here.Path;
        }
        await EnqueueAsync(request);
        return request;
    }

    /// <summary>The archive paths a job selects for these rows: each file's stored path, each folder's path (which
    /// selects everything below it).</summary>
    internal static List<string> IncludePaths(ShownArchive shown, IEnumerable<ArchiveRow> rows)
    {
        var include = new List<string>();
        foreach (var r in rows)
        {
            if (r.Item is { } i) include.Add(i.Path);
            else if (r.Folder is { } f)
            {
                if (f.IsUnsafe) continue;
                include.Add(f.Path);
                foreach (var e in f.Entries) if (e.Path.TrimEnd('/') != f.Path) include.Add(e.Path.TrimEnd('/'));
            }
        }
        return include;
    }

    /// <summary>Tests the archive as a job.</summary>
    internal async Task<JobRequest?> TestAsync()
    {
        if (_shown is not { } shown) return null;
        var request = new JobRequest { Kind = JobKind.Test, Inputs = [shown.Path], Password = shown.Kind == ArchiveKind.Osa ? null : shown.Password };
        await EnqueueAsync(request);
        return request;
    }

    private async Task EnqueueAsync(JobRequest request)
    {
        try
        {
            if (EnqueueOverride is { } enqueue) await enqueue(request);
            else await Host.Jobs.EnqueueAsync(request);
            if (TopLevel.GetTopLevel(this) is MainWindow main) main.Navigate(PageNames.Jobs);
        }
        catch (HostUnavailableException)
        {
            ShowError("Osmium is not running in the background, so jobs cannot start. Start Osmium and try again.");
        }
    }

    // ------------------------------------------------------------------ recover

    /// <summary>Recover files from a damaged .osa into a folder next to it (or one the user picks).</summary>
    internal async Task RecoverAsync(string archive)
    {
        if (!IsOsa(archive))
        {
            ShowError("Recovery works for .osa archives only.");
            return;
        }
        string suggested = ExtractDestination.For(archive, " (recovered)");
        string? destination = RecoverDestinationOverride is { } pick ? pick(suggested)
            : await Ui.PickFolderAsync("Recover files to") is { } chosen ? ExtractDestination.Unique(chosen, ArchiveSources.StemOf(archive) + " (recovered)") : null;
        if (destination is null) return;
        var dialog = new OperationDialog("Recovering · .osa", System.IO.Path.GetFileName(archive));
        using var hold = Host.Linger?.Hold("recover files");
        var shownDialog = Ui.Unattended is null ? dialog.ShowModalAsync() : Task.CompletedTask;
        SalvageResult? result = null;
        double expansion = 1000;
        try
        {
            while (true)
            {
                var options = new SalvageOptions
                {
                    CheckFreeSpace = true,
                    MaxExpansion = expansion,
                    MemoryBudget = MemoryLimit(),
                    MaxParallelBlocks = 2,
                    Progress = p => Dispatcher.UIThread.Post(() => dialog.Report(p.Total > 0 ? (double)p.Done / p.Total : null, p.Phase)),
                };
                string? password = _shown is { } s && s.Path == archive ? s.Password : null;
                result = await Task.Run(() => Salvage.Run(archive, destination, () => password ?? AskPasswordFromWorker(archive), options, dialog.Token));
                if (result.Refused is { } why && expansion < double.PositiveInfinity && why.Contains("expands", StringComparison.Ordinal))
                {
                    dialog.Hide();
                    if (!await ExpansionPrompt.AskText(System.IO.Path.GetFileName(archive), DisplayText.Message(why))) break;
                    expansion = double.PositiveInfinity;
                    if (Ui.Unattended is null) dialog.Show();
                    continue;
                }
                break;
            }
        }
        catch (OperationCanceledException) { result = null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or PasswordRequiredException or WrongPasswordException)
        {
            ShowError(e is WrongPasswordException ? "Wrong password. Nothing was recovered." : DisplayText.Message(e.Message));
        }
        finally
        {
            dialog.Finish();
            await shownDialog;
        }
        if (result is null) return;
        LastRecovery = result;
        if (Ui.Unattended is null) await new RecoverDialog(result).ShowModalAsync();
    }

    // ------------------------------------------------------------------ dropping

    public bool CanDrop(IReadOnlyList<string> paths)
    {
        bool archive = paths.Count == 1 && LooksLikeArchive(paths[0]);
        SetDropHighlight(archive && _shown is null);
        return paths.Count > 0;
    }

    public void Drop(IReadOnlyList<string> paths)
    {
        SetDropHighlight(false);
        if (paths.Count == 1 && LooksLikeArchive(paths[0]))
        {
            OpenArchive(paths[0]);
            return;
        }
        ShowInfo("To make an archive from these files, use the Compress page.", "Go to Compress", () =>
        {
            if (TopLevel.GetTopLevel(this) is MainWindow main)
            {
                main.Navigate(PageNames.Compress);
                main.CompressPage.AddPaths(paths);
            }
        });
    }

    private void SetDropHighlight(bool on) => _files.DropHighlight = on;

    internal static bool LooksLikeArchive(string path)
    {
        if (Directory.Exists(path)) return false;
        string lower = path.ToLowerInvariant();
        if (ArchiveSources.Extensions.Any(e => lower.EndsWith(e, StringComparison.Ordinal))) return true;
        try { return ArchiveSources.Detect(path) is not null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }
}

/// <summary>The expansion question (S2.3's wording), asked through the kit's themed question with Stop as the default;
/// unattended it reports the text and answers no.</summary>
internal static class ExpansionPrompt
{
    public static Task<bool> AskAsync(string archiveName, ExpansionLimitException e, string ask, string yes)
    {
        var q = ArchiveOpenFlow.ExpansionQuestion(DisplayText.Escape(archiveName), e, ask, yes);
        return Ui.AskAsync(q.Text, q.Yes, q.No, q.Title);
    }

    /// <summary>For Recover files, whose refusal comes as text.</summary>
    public static Task<bool> AskText(string archiveName, string why) =>
        Ui.AskAsync($"{DisplayText.Escape(archiveName)}: {why} Archives like this are sometimes made to fill the disk. Recover anyway?", "Extract anyway", "Stop", "Large expansion");
}
