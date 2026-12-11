using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Core.Analysis;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using Osmium.Core.Text;
using Osmium.Desktop.Tray;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Pages.Parts;
using Osmium.Ui.Settings;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Pages;

/// <summary>
/// The Lab page: every candidate pipeline of a profile compresses and decompresses a sample of one file, the round trip
/// is checked, and size is compared with speed. The run happens in this window process, one at a time, held as a
/// running operation so the process does not end under it; it stops when the main window closes. Every member here is
/// part of what the shell, the host and the self-test call; each completes once the page shows the result.
/// </summary>
[LayoutStrict]
public partial class LabPage : UserControl, IPage, IStopsOnClose
{
    internal const string Lede = "Benchmark: compress and decompress a sample with each candidate, verify the round trip, and compare size against speed.";
    /// <summary>The largest sample, in MiB: it is held in memory twice (the data and its round trip).</summary>
    internal const int MaxSampleMiB = 256;

    private readonly PageHeader _header = new() { Title = "Lab", Lede = Lede };
    private readonly MiddleEllipsis _file = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _analysis = PageParts.Caption();
    private readonly ComboBox _profile = new() { MinWidth = 140 };
    private readonly TextBox _sample = new() { Text = "4", Width = 80, HorizontalContentAlignment = HorizontalAlignment.Right, Classes = { "num" } };
    private readonly Button _run, _stop, _saveBest;
    private readonly Meter _meter = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _progress = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _progressPipeline = new() { Classes = { "mono" }, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _running;
    private readonly StatTiles _tiles = new();
    private readonly StatTile _smallest = new() { Label = "Smallest" }, _fastest = new() { Label = "Fastest to extract" },
        _count = new() { Label = "Candidates" }, _sampleTile = new() { Label = "Sample" };
    private readonly OsmiumList _list = new() { ListName = "Lab results", Height = 260 };
    private readonly OsmiumListColumn<LabRow> _sizeColumn;
    private readonly List<LabRow> _rows = [];
    private string? _path;
    private CancellationTokenSource? _cts;
    private Task _current = Task.CompletedTask;
    private int _runId;
    private bool _busy;
    /// <summary>The finished or stopped run's file: Save best as rule saves only its results.</summary>
    private string? _resultsFile;
    private Window? _window;

    public LabPage() : this(HostLink.Offline()) { }

    public LabPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
        Styles.Add(PageStyles.CompactScrollBars());

        foreach (var p in Profile.All) _profile.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Name });
        _profile.SelectedItem = _profile.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag! == "insane");
        _profile.SelectionChanged += (_, _) => UpdateSpec();
        _sample.TextChanged += (_, _) => UpdateSpec();

        var choose = PageParts.Button("Choose file…", () => _ = ChooseAsync());
        _run = PageParts.Button("Run", () => _ = RunAsync(), primary: true, name: "Run the benchmark");
        _stop = PageParts.Button("Stop", () => _cts?.Cancel(), name: "Stop the benchmark");
        _saveBest = PageParts.Button("Save best as rule", () => _ = SaveBestAsync());
        _file.Classes.Add("user");
        var fileRow = new DockPanel();
        DockPanel.SetDock(choose, Dock.Right);
        choose.Margin = new Thickness(12, 0, 0, 0);
        fileRow.Children.AddRange([choose, _file]);
        var options = PageParts.Row(PageParts.Label("Candidates from", _profile), _profile, PageParts.Label("Sample (MiB)", _sample), _sample);
        var actions = PageParts.Row(_run, _stop, _saveBest);
        _meter.Margin = new Thickness(0, 4, 0, 0);
        _running = new StackPanel { Spacing = 6, IsVisible = false, Children = { _meter, _progress, _progressPipeline } };
        AutomationProperties.SetLiveSetting(_progress, AutomationLiveSetting.Polite);
        var setup = PageParts.Card("Setup", new StackPanel { Spacing = 12, Children = { fileRow, _analysis, options, actions, _running } });

        _tiles.Tiles.AddRange([_smallest, _fastest, _count, _sampleTile]);
        _tiles.IsVisible = false;
        _sizeColumn = new OsmiumListColumn<LabRow>("Size", r => TrayText.Bytes(r.Size), (a, b) => a.Size.CompareTo(b.Size), ColumnClass.Number, 100);
        _list.Columns =
        [
            _sizeColumn,
            new OsmiumListColumn<LabRow>("Ratio", r => r.Ratio.ToString("P2", CultureInfo.CurrentCulture), (a, b) => a.Ratio.CompareTo(b.Ratio), ColumnClass.Number, 80),
            new OsmiumListColumn<LabRow>("Compress MB/s", r => r.Encode.ToString("F1", CultureInfo.CurrentCulture), (a, b) => a.Encode.CompareTo(b.Encode), ColumnClass.Number, 120),
            new OsmiumListColumn<LabRow>("Extract MB/s", r => r.Decode.ToString("F1", CultureInfo.CurrentCulture), (a, b) => a.Decode.CompareTo(b.Decode), ColumnClass.Number, 110),
            new OsmiumListColumn<LabRow>("Pipeline", r => r.Pipeline, (a, b) => string.Compare(a.Pipeline, b.Pipeline, StringComparison.Ordinal), ColumnClass.Flex, cell: PipelineCell),
            new OsmiumListColumn<LabRow>("Note", NoteOf, null, ColumnClass.Text, 140, cell: NoteCell),
        ];
        _list.EmptyState = new EmptyState
        {
            Glyph = "Lab", Title = "Pick a file to benchmark", ActionText = "Choose file…",
            Hint = "Every candidate pipeline of the chosen profile compresses and decompresses a sample of it, and the round trip is checked.",
        };
        _list.EmptyState.ActionClick += (_, _) => _ = ChooseAsync();
        _list.SortBy(_sizeColumn, descending: false);
        var results = PageParts.Card("Results", new StackPanel { Spacing = 16, Children = { _tiles, _list } });

        var body = new StackPanel { Spacing = 16, Children = { setup, results } };
        var scroll = PageParts.Scroll(body);
        scroll.Padding = new Thickness(0, 0, 12, 16);
        Content = PageParts.Frame(_header, scroll);

        AttachedToVisualTree += (_, _) =>
        {
            // A run stops when the main window closes; switching pages leaves it running.
            if (_window is null && TopLevel.GetTopLevel(this) is Window w)
            {
                _window = w;
                w.Closed += (_, _) => _cts?.Cancel();
            }
        };
        SetFileText();
        UpdateButtons();
        UpdateSpec();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    internal bool Running => _busy;

    /// <summary>Closing the window stops a run, so the closing question names it.</summary>
    public string? RunningOperation => _busy ? OperationName : null;

    /// <summary>The run's name, in the closing question and in the tray's exit question.</summary>
    internal const string OperationName = "The Lab run";
    internal IReadOnlyList<LabRow> Results => _rows;
    internal OsmiumList List => _list;
    internal StatTile SmallestTile => _smallest;
    internal Button SaveBestButton => _saveBest;
    internal Button RunButton => _run;

    public void Activated() { }

    /// <summary>The file to benchmark.</summary>
    public void SetFile(string path)
    {
        if (_path == path) return;
        _path = path;
        _analysis.Text = "";
        SetFileText();
        UpdateButtons();
    }

    /// <summary>Selects a profile by its name.</summary>
    public void SelectProfile(string profile)
    {
        if (_profile.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == profile) is { } item) _profile.SelectedItem = item;
    }

    private string ProfileName => (_profile.SelectedItem as ComboBoxItem)?.Tag as string ?? "insane";

    private int? SampleMiB =>
        int.TryParse((_sample.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out int n) && n >= 1 && n <= MaxSampleMiB ? n : null;

    private void SetFileText()
    {
        _file.FullText = _path ?? "No file chosen";
        if (_path is null) _file.Classes.Remove("user"); else if (!_file.Classes.Contains("user")) _file.Classes.Add("user");
    }

    private void UpdateSpec() =>
        _header.Spec = $"Lab · {ProfileName} candidates · sample {(SampleMiB is { } n ? n.ToString(CultureInfo.InvariantCulture) : "?")} MiB";

    private void UpdateButtons()
    {
        bool running = Running;
        _run.IsEnabled = !running && _path is not null;
        _stop.IsEnabled = running;
        _saveBest.IsEnabled = !running && _rows.Count > 0 && _resultsFile is not null && _resultsFile == _path && Host.Connected;
        AutomationProperties.SetHelpText(_saveBest, !Host.Connected ? new HostUnavailableException().Message : "Saves the smallest result as a rule for files with this name.");
    }

    private async Task ChooseAsync()
    {
        if (Running) return;
        if ((await Ui.PickFilesAsync("Choose a file to benchmark", [], multiple: false)).FirstOrDefault() is { } f) SetFile(f);
    }

    // ------------------------------------------------------------------ the run

    /// <summary>One candidate's measurement, tagged with its run.</summary>
    internal sealed record LabRow(int Run, long Size, double Ratio, double Encode, double Decode, string Pipeline)
    {
        public bool Smallest { get; set; }
        public bool FastestExtract { get; set; }
    }

    private static string NoteOf(LabRow r) =>
        r.Smallest && r.FastestExtract ? "smallest, fastest to extract" : r.Smallest ? "smallest" : r.FastestExtract ? "fastest to extract" : "";

    private static Control PipelineCell(LabRow r) => new TextBlock
    {
        Text = r.Pipeline, Classes = { "mono" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        Margin = new Thickness(8, 0), [ToolTip.TipProperty] = r.Pipeline,
    };

    private static Control NoteCell(LabRow r) => new TextBlock
    {
        Text = NoteOf(r), Classes = { "strong" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        Margin = new Thickness(8, 0),
    };

    /// <summary>Runs the benchmark: every candidate of the chosen profile on the file's sample, one after another.
    /// Completes when every candidate has run or the run stopped. A run already going is not started twice.</summary>
    public Task RunAsync()
    {
        if (Running) return _current;
        if (_path is null) return Ui.InfoAsync("Choose a file first.");
        if (SampleMiB is not { } mib) return Ui.ErrorAsync($"Enter a sample size from 1 to {MaxSampleMiB} MiB.", "Lab");
        _busy = true;
        _current = RunCoreAsync(_path, Profile.ByName(ProfileName), (long)mib << 20);
        UpdateButtons();
        return _current;
    }

    private async Task RunCoreAsync(string path, Profile profile, long sampleLen)
    {
        using var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;
        int run = ++_runId;
        using var operation = Host.BeginOperation(OperationName); // Exit names it; the window process does not linger out
        _rows.Clear();
        _resultsFile = null;
        ShowResults();
        _running.IsVisible = true;
        _meter.Value = null;
        _progress.Text = "Analysing the file…";
        _progressPipeline.Text = "";
        try
        {
            // The encoders the jobs use (Use only the built-in encoders, the crash fallback), chosen before anything here
            // compresses.
            if (Host.Encoders is { } encoders) await encoders.ChooseAsync(Host);
            if (run != _runId) return;
            var (an, data, total) = await Task.Run(() =>
            {
                var a = Sniffer.Analyze(path, profile.SampleWindows);
                long len = new FileInfo(path).Length;
                using var h = File.OpenHandle(path);
                var d = len <= sampleLen ? File.ReadAllBytes(path) : Sniffer.SampleBody(h, len, (int)Math.Max(1, sampleLen / 65536));
                return (a, d, len);
            }, ct);
            if (run != _runId) return;
            _analysis.Text = $"{TrayText.Bytes(total)} · {an.Summary}";
            _sampleTile.Value = TrayText.Bytes(data.Length);
            _sampleTile.Caption = data.Length < total ? "a sample of the file" : "the whole file";
            var candidates = Candidates.For(an.Class, an, profile, MethodRegistry.Default);
            for (int i = 0; i < candidates.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var spec = candidates[i];
                _meter.Value = (double)i / candidates.Count;
                _progress.Text = $"Testing {i + 1} of {candidates.Count}";
                _progressPipeline.Text = spec.ToString();
                var row = await Task.Run(() =>
                {
                    var sw = Stopwatch.StartNew();
                    var (desc, payload) = PipelineExecutor.Encode(spec, data, new CodecContext { Token = ct });
                    double te = sw.Elapsed.TotalSeconds;
                    sw.Restart();
                    var back = PipelineExecutor.Decode(desc, payload, new CodecContext { Token = ct });
                    double td = sw.Elapsed.TotalSeconds;
                    if (!back.AsSpan().SequenceEqual(data)) throw new InvalidDataException($"The round trip of {spec} did not give back the data.");
                    return new LabRow(run, payload.Length, (double)payload.Length / Math.Max(1, data.Length),
                        data.Length / 1e6 / Math.Max(te, 1e-6), data.Length / 1e6 / Math.Max(td, 1e-6), spec.ToString());
                }, ct);
                if (run != _runId) return; // a newer run took over: this one's rows never show
                _rows.Add(row);
                ShowResults();
            }
            _resultsFile = path;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (run == _runId && _rows.Count > 0) _resultsFile = path; // stopped: what ran is kept
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            if (run == _runId) await Ui.ErrorAsync(DisplayText.Message(e.Message), "Lab");
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            if (run == _runId)
            {
                _busy = false;
                _running.IsVisible = false;
                UpdateButtons();
            }
        }
    }

    private void ShowResults()
    {
        foreach (var r in _rows) r.Smallest = r.FastestExtract = false;
        var smallest = _rows.MinBy(r => r.Size);
        var fastest = _rows.MaxBy(r => r.Decode);
        if (smallest is not null) smallest.Smallest = true;
        if (fastest is not null) fastest.FastestExtract = true;
        var sortedBy = _list.SortColumn;
        _list.ItemsSource = _rows.ToList();
        if (sortedBy is not null) _list.SortBy(sortedBy, _list.SortDescending);
        _tiles.IsVisible = _rows.Count > 0;
        if (smallest is not null)
        {
            _smallest.Value = TrayText.Bytes(smallest.Size);
            _smallest.Caption = smallest.Ratio.ToString("P1", CultureInfo.CurrentCulture) + " of the sample";
            _smallest.Bar = Math.Clamp(smallest.Ratio, 0, 1);
        }
        if (fastest is not null)
        {
            _fastest.Value = fastest.Decode.ToString("F1", CultureInfo.CurrentCulture) + " MB/s";
            _fastest.Caption = TrayText.Bytes(fastest.Size);
            ToolTip.SetTip(_fastest, fastest.Pipeline);
        }
        _count.Value = _rows.Count.ToString(CultureInfo.CurrentCulture);
    }

    /// <summary>Saves the smallest result (whatever the sort) as a global rule for files with this name, through the
    /// tray process, which writes rules.json.</summary>
    private async Task SaveBestAsync()
    {
        if (_resultsFile is not { } file || _rows.MinBy(r => r.Size) is not { } best) return;
        try
        {
            string json = await Host.Rules.LoadAsync();
            if (!RulesPage.TryParse(json, out var rs, out var error))
            {
                await Ui.ErrorAsync("rules.json does not parse, so the rule was not added: " + error, "Rule not saved");
                return;
            }
            string name = Path.GetFileName(file);
            var ids = rs!.Rules.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            string id = "lab-" + name.ToLowerInvariant();
            for (int n = 2; ids.Contains(id); n++) id = $"lab-{name.ToLowerInvariant()}-{n.ToString(CultureInfo.InvariantCulture)}";
            rs.Rules.Add(new Rule
            {
                Id = id,
                Description = "Best pipeline found in the Lab",
                Match = new RuleMatch { Globs = ["**/" + name] },
                Actions = new RuleActions { Pipeline = best.Pipeline, Solid = "own" },
                Origin = new RuleOrigin { Type = "tuned", At = DateTime.UtcNow },
            });
            if (await Host.Rules.SaveAsync(rs.ToJson()) is { } reason) { await Ui.ErrorAsync(reason, "Rule not saved"); return; }
            await Ui.InfoAsync($"Saved as the global rule {DisplayText.Escape(id)} (Rules page).");
        }
        catch (HostUnavailableException e) { await Ui.ErrorAsync(e.Message, "Rule not saved"); }
    }
}
