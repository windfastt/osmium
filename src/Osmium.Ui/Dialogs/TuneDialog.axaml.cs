using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Core.Analysis;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using Osmium.Core.Text;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Tray;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Pages.Parts;
using Osmium.Ui.Settings;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Dialogs;

/// <summary>
/// The Tune dialog: one file's pipeline ("patch") built by hand (filters in order, a codec and its parameters) or
/// typed, tried on the file (Quick test), or searched for (Deep auto-tune). Nothing changes until OK; Cancel and Esc
/// leave the request as it was. One run at a time; closing the dialog stops it, also before the file's analysis is
/// done. <see cref="Analysis"/> completes once the file's analysis is shown.
/// </summary>
[LayoutStrict]
public partial class TuneDialog : ThemedDialog
{
    /// <summary>The size the dialog asks for; it takes at most 90 % of the owner screen's working area.</summary>
    internal static readonly Size Natural = new(860, 760);

    private readonly string _path;
    private readonly TextBox _pipeline = new();
    private readonly TextBlock _valid = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _filters = new() { Spacing = 2 };
    private readonly Dictionary<string, CheckBox> _filterBoxes = new(StringComparer.Ordinal);
    private readonly ComboBox _codec = new() { MinWidth = 180 };
    private readonly TextBlock _codecDescription = new() { Classes = { "caption", "prose" }, TextWrapping = TextWrapping.Wrap };
    private readonly SettingsRenderer _params = new() { HumanizeEnums = false, Flat = true };
    private readonly TextBox _result = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, MaxHeight = 160, IsVisible = false };
    private readonly TextBlock _resultHint = new() { Classes = { "caption", "prose" }, TextWrapping = TextWrapping.Wrap, Text = "Quick test compresses and extracts the file (or a 16 MiB sample of it) with the pipeline above. Deep auto-tune searches for the best pipeline with the chosen profile." };
    private readonly ComboBox _profile = new() { MinWidth = 110 };
    private readonly TextBlock _info = new() { Classes = { "caption", "prose" }, TextWrapping = TextWrapping.Wrap, Text = "Analysing…" };
    private readonly Button _quick, _deep, _stop;
    private readonly Dictionary<string, ParamValues> _paramState = new(StringComparer.Ordinal);
    /// <summary>The filter stages in the user's order, each with its parameters; the builder never reorders or resets them.</summary>
    private List<StageSpec> _filterStages = [];
    private readonly Action<string> _pipelineSetByCode;
    /// <summary>Cancelled when the dialog closes: every run and the analysis stop then.</summary>
    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource? _run;
    private Task _running = Task.CompletedTask;
    private bool _syncing, _busy;

    public TuneDialog() : this(HostLink.Offline(), "", null, "balanced", startDeep: false) { }

    /// <param name="host">The host link.</param>
    /// <param name="path">The file to tune.</param>
    /// <param name="current">Its current patch's pipeline, if any.</param>
    /// <param name="profile">The profile the Compress page has selected.</param>
    /// <param name="startDeep">Start the deep search at once.</param>
    public TuneDialog(HostLink host, string path, string? current, string profile, bool startDeep)
    {
        InitializeComponent();
        Host = host;
        FilePath = path;
        _path = path;
        Title = "Tune — " + DisplayText.Escape(Path.GetFileName(path));
        SizeToContent = SizeToContent.Manual;
        CanResize = true;
        Width = Natural.Width;
        Height = Natural.Height;
        MinWidth = 640;
        MinHeight = 480;
        Styles.Add(PageStyles.CompactScrollBars());

        // The pipeline.
        _pipeline.TextWrapping = TextWrapping.Wrap;
        _pipeline.Bind(TextBox.FontFamilyProperty, _pipeline.GetResourceObservable("FontMono"));
        AutomationProperties.SetName(_pipeline, "Pipeline (filters and codec)");
        _pipelineSetByCode = SettingsRenderer.OnEdited(_pipeline, _ => SyncFromText());
        _valid.Classes.Add("caption");
        var pipelineCard = new Card { Header = "Pipeline", Content = new StackPanel { Spacing = 6, Children = { _pipeline, _valid } } };

        // The builder: filters in order, the codec and its parameters.
        var reg = MethodRegistry.Default;
        foreach (var f in reg.Filters)
        {
            var cb = new CheckBox { Content = f.Name };
            AutomationProperties.SetName(cb, f.Name);
            ToolTip.SetTip(cb, f.Description);
            cb.IsCheckedChanged += (_, _) => FilterToggled(f.Name, cb.IsChecked == true);
            _filterBoxes[f.Name] = cb;
            _filters.Children.Add(cb);
        }
        foreach (var c in reg.Codecs) _codec.Items.Add(new ComboBoxItem { Content = c.Name, Tag = c.Name });
        AutomationProperties.SetName(_codec, "Codec");
        _codec.SelectionChanged += (_, _) => { if (_syncing) return; RenderParams(); SyncFromBuilder(); };
        var filtersLabel = new TextBlock { Text = "Filters, in order", Classes = { "strong" } };
        var codecLabel = new TextBlock { Text = "Codec", Classes = { "strong" }, Margin = new Thickness(0, 12, 0, 0) };
        var left = new StackPanel { Spacing = 6, Width = 220, Children = { filtersLabel, _filters, codecLabel, _codec } };
        var right = new StackPanel { Spacing = 8, Children = { _codecDescription, _params } };
        var builder = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Grid.SetColumn(right, 1);
        right.Margin = new Thickness(20, 0, 0, 0);
        builder.Children.AddRange([left, right]);
        var builderCard = new Card { Header = "Build", Content = builder };

        // Trying it.
        foreach (var p in new[] { "ultra", "insane", "max" }) _profile.Items.Add(new ComboBoxItem { Content = p, Tag = p });
        _profile.SelectedItem = _profile.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == profile)
                                ?? _profile.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag! == "insane");
        _quick = PageParts.Button("Quick test", () => _ = QuickTestAsync());
        _deep = PageParts.Button("Deep auto-tune", () => _ = DeepTuneAsync());
        _stop = PageParts.Button("Stop", () => _run?.Cancel(), name: "Stop the test or the search");
        _result.Bind(TextBox.FontFamilyProperty, _result.GetResourceObservable("FontMono"));
        AutomationProperties.SetName(_result, "Result");
        var tryRow = PageParts.Row(_quick, PageParts.Label("Deep auto-tune with", _profile), _profile, _deep, _stop);
        var tryCard = new Card { Header = "Try it", Content = new StackPanel { Spacing = 10, Children = { tryRow, _resultHint, _result } } };

        var heading = new TextBlock { Text = DisplayText.Escape(Path.GetFileName(path)), Classes = { "heading" }, TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 16, Children = { new StackPanel { Spacing = 4, Children = { heading, _info } }, pipelineCard, builderCard, tryCard } };
        Body = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 12, 0) };

        AddButton("Cancel", () => { Pipeline = null; Close(); }, isCancel: true);
        AddButton("Use this pipeline", () => _ = AcceptAsync(), isDefault: true, primary: true);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control)) { _ = AcceptAsync(); e.Handled = true; }
        };
        Opened += (_, _) => FitToScreen();
        Closed += (_, _) => { _life.Cancel(); _run?.Cancel(); };

        SetPipeline(current is null or "store" or "exclude" ? "lzma" : current);
        UpdateRunButtons();
        Analysis = AnalyseAsync(current, startDeep);
    }

    public HostLink Host { get; }

    /// <summary>The file being tuned.</summary>
    public string FilePath { get; }

    /// <summary>The pipeline chosen with OK, in canonical form; null when cancelled.</summary>
    public string? Pipeline { get; private set; }

    /// <summary>Completes once the file's analysis is shown.</summary>
    internal Task Analysis { get; }

    /// <summary>The run going now (a quick test or a deep search), or a completed task.</summary>
    internal Task Running => _running;

    internal TextBox PipelineBox => _pipeline;
    internal TextBlock Validity => _valid;
    internal IReadOnlyDictionary<string, CheckBox> FilterBoxes => _filterBoxes;
    internal SettingsRenderer Parameters => _params;
    internal Button QuickTestButton => _quick;
    internal Button DeepTuneButton => _deep;
    internal TextBox ResultBox => _result;
    internal bool IsClosed => _life.IsCancellationRequested;

    /// <summary>Takes at most 90 % of the owner screen's working area, so OK and Cancel stay on screen.</summary>
    private void FitToScreen()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;
        var area = screen.WorkingArea.Size.ToSize(screen.Scaling);
        Width = Math.Min(Natural.Width, area.Width * 0.9);
        Height = Math.Min(Natural.Height, area.Height * 0.9);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
    }

    /// <summary>The size for a working area (DIPs): what <see cref="FitToScreen"/> picks.</summary>
    internal static Size SizeFor(Size workingArea) =>
        new(Math.Min(Natural.Width, workingArea.Width * 0.9), Math.Min(Natural.Height, workingArea.Height * 0.9));

    // ------------------------------------------------------------------ analysis

    private async Task AnalyseAsync(string? current, bool startDeep)
    {
        var ct = _life.Token;
        if (_path.Length == 0 || !File.Exists(_path)) { _info.Text = "No file."; return; }
        try
        {
            var a = await Task.Run(() => Sniffer.Analyze(_path, 32), ct);
            if (ct.IsCancellationRequested) return;
            _info.Text = $"{TrayText.Bytes(new FileInfo(_path).Length)} · {a.Summary}";
            if (current is null)
                SetPipeline(Candidates.Default(a.Class, a, Profile.ByName("max"), MethodRegistry.Default).ToString());
            if (startDeep && !ct.IsCancellationRequested) _ = DeepTuneAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!ct.IsCancellationRequested) _info.Text = "The file could not be read: " + DisplayText.Message(e.Message);
        }
    }

    // ------------------------------------------------------------------ the builder and the text

    private void SetPipeline(string text)
    {
        _pipeline.Text = text;
        SyncFromText();
        _pipelineSetByCode(text);
    }

    private string CodecName => (_codec.SelectedItem as ComboBoxItem)?.Tag as string ?? "lzma";

    private void RenderParams()
    {
        var m = MethodRegistry.Default.Get(CodecName);
        if (!_paramState.ContainsKey(m.Name)) _paramState[m.Name] = ParamValues.Empty;
        // On/off parameters as check boxes, choices by their names verbatim, sizes as "64M"; the values map back unchanged.
        var descs = ParamDescriptors.For(m, () => _paramState[m.Name], p => { _paramState[m.Name] = p; SyncFromBuilder(); });
        _params.ClearRejected();
        _codecDescription.Text = m.Description;
        _params.Render(descs, descs, () => true);
    }

    private void FilterToggled(string name, bool on)
    {
        if (_syncing) return;
        if (on && !_filterStages.Any(s => s.Method.Name == name)) _filterStages.Add(MethodRegistry.Default.Stage(name));
        if (!on) _filterStages.RemoveAll(s => s.Method.Name == name);
        SyncFromBuilder();
    }

    /// <summary>The builder changed: the pipeline text is rebuilt from the filter stages as they are (order and
    /// parameters kept) and the codec with its parameters.</summary>
    private void SyncFromBuilder()
    {
        if (_syncing) return;
        var codec = MethodRegistry.Default.Get(CodecName);
        var stages = _filterStages.ToList();
        stages.Add(new StageSpec(codec, _paramState.GetValueOrDefault(codec.Name) ?? ParamValues.Empty));
        try
        {
            string text = new PipelineSpec(stages).ToString();
            _syncing = true;
            _pipeline.Text = text;
            _pipelineSetByCode(text);
            ShowValid(PipelineSpec.Parse(text, MethodRegistry.Default));
        }
        catch (Exception e) when (e is ArgumentException or FormatException) { ShowInvalid(e.Message); }
        finally { _syncing = false; }
    }

    /// <summary>The text changed: the builder follows it.</summary>
    private void SyncFromText()
    {
        if (_syncing) return;
        PipelineSpec spec;
        try { spec = PipelineSpec.Parse(_pipeline.Text ?? "", MethodRegistry.Default); }
        catch (Exception e) when (e is FormatException or ArgumentException) { ShowInvalid(e.Message); return; }
        ShowValid(spec);
        _syncing = true;
        try
        {
            _filterStages = spec.Filters.ToList();
            foreach (var (name, cb) in _filterBoxes) cb.IsChecked = _filterStages.Any(f => f.Method.Name == name);
            _paramState[spec.Codec.Method.Name] = spec.Codec.Params;
            _codec.SelectedItem = _codec.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag! == spec.Codec.Method.Name);
        }
        finally { _syncing = false; }
        RenderParams();
    }

    private void ShowValid(PipelineSpec spec)
    {
        _valid.Text = string.Create(CultureInfo.CurrentCulture,
            $"Valid · encode about {spec.Stages.Sum(s => 1 / s.Method.EncodeSpeed(s.Params)):F2} s/MB, decode about {spec.Stages.Sum(s => 1 / s.Method.DecodeSpeed(s.Params)):F2} s/MB")
            + (spec.Experimental ? " · experimental" : "");
        _valid.ClearValue(TextBlock.ForegroundProperty);
        _validInk?.Dispose();
        _validInk = null;
    }

    private IDisposable? _validInk;

    private void ShowInvalid(string message)
    {
        _valid.Text = "Not a valid pipeline: " + message;
        _validInk?.Dispose();
        _validInk = _valid.Bind(TextBlock.ForegroundProperty, _valid.GetResourceObservable(Tokens.Danger));
    }

    // ------------------------------------------------------------------ runs

    private void UpdateRunButtons()
    {
        bool running = _busy;
        _quick.IsEnabled = _deep.IsEnabled = !running;
        _stop.IsEnabled = running;
    }

    private void ShowResult(string text)
    {
        _result.Text = text;
        _result.IsVisible = true;
        _resultHint.IsVisible = false;
    }

    /// <summary>Starts a run unless one is going (one at a time); it stops with Stop or when the dialog closes.</summary>
    private Task Start(Func<CancellationToken, Task> run)
    {
        if (_busy || _life.IsCancellationRequested) return _running;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _run = cts;
        _busy = true;
        _running = RunAsync(run, cts);
        UpdateRunButtons();
        return _running;
    }

    private async Task RunAsync(Func<CancellationToken, Task> run, CancellationTokenSource cts)
    {
        try { await run(cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!_life.IsCancellationRequested) ShowResult("Stopped.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            if (!_life.IsCancellationRequested) ShowResult(DisplayText.Message(e.Message));
        }
        finally
        {
            if (ReferenceEquals(_run, cts)) _run = null;
            _busy = false;
            cts.Dispose();
            if (!_life.IsCancellationRequested) UpdateRunButtons();
        }
    }

    internal Task QuickTestAsync()
    {
        PipelineSpec spec;
        try { spec = PipelineSpec.Parse(_pipeline.Text ?? "", MethodRegistry.Default); }
        catch (Exception e) when (e is FormatException or ArgumentException) { return Ui.ErrorAsync(e.Message); }
        return Start(async ct =>
        {
            ShowResult($"Testing {spec} …");
            string path = _path;
            var r = await Task.Run(() =>
            {
                long len = new FileInfo(path).Length;
                byte[] data;
                using (var h = File.OpenHandle(path))
                    data = len <= (16 << 20) ? File.ReadAllBytes(path) : Sniffer.SampleBody(h, len, 256);
                var sw = Stopwatch.StartNew();
                var (d, payload) = PipelineExecutor.Encode(spec, data, new CodecContext { Token = ct });
                var te = sw.Elapsed;
                sw.Restart();
                var back = PipelineExecutor.Decode(d, payload, new CodecContext { Token = ct });
                if (!back.AsSpan().SequenceEqual(data)) throw new InvalidDataException("The round trip did not give back the data. Please report this pipeline.");
                return (In: data.Length, Out: payload.Length, Encode: te, Decode: sw.Elapsed, Sample: len > data.Length);
            }, ct);
            ShowResult(string.Create(CultureInfo.CurrentCulture,
                $"{spec}{Environment.NewLine}{TrayText.Bytes(r.In)}{(r.Sample ? " sample" : "")} → {TrayText.Bytes(r.Out)} ({(double)r.Out / Math.Max(1, r.In):P2}){Environment.NewLine}compress {r.Encode.TotalSeconds:F2} s, extract {r.Decode.TotalSeconds:F2} s · round trip verified"));
        });
    }

    internal Task DeepTuneAsync()
    {
        string profileName = (_profile.SelectedItem as ComboBoxItem)?.Tag as string ?? "insane";
        return Start(async ct =>
        {
            ShowResult($"Searching with the {profileName} profile (successive halving and hill climbing)…");
            var rules = await GlobalRulesAsync();
            ct.ThrowIfCancellationRequested();
            var po = JobManager.BuildPlanOptions(Host.Settings.Current, new JobRequest { Profile = profileName }, rules, null);
            po = po with { Profile = po.Profile with { RaceTopTwo = false } };
            string path = _path;
            var plan = await Task.Run(() => new Planner(po).BuildAsync(Scanner.Scan([path], ct: ct), ct), ct);
            if (ct.IsCancellationRequested) return;
            var g = plan.Groups.FirstOrDefault();
            if (g?.Spec is null) { ShowResult("Nothing to tune (an empty file?)."); return; }
            SetPipeline(g.Spec.ToString());
            ShowResult(string.Join(Environment.NewLine, g.Explain));
        });
    }

    /// <summary>The global rules the deep search obeys (none when the tray process does not answer or the file is invalid).</summary>
    private async Task<RuleSet> GlobalRulesAsync()
    {
        if (!Host.Connected) return new RuleSet();
        try
        {
            string json = await Host.Rules.LoadAsync();
            return Pages.RulesPage.TryParse(json, out var rs, out _) ? rs! : new RuleSet();
        }
        catch (HostUnavailableException) { return new RuleSet(); }
    }

    private async Task AcceptAsync()
    {
        if (_params.Errors.Count > 0)
        {
            await Ui.ErrorAsync("Correct these parameters first:\n\n" + string.Join("\n", _params.Errors));
            return;
        }
        try
        {
            Pipeline = PipelineSpec.Parse(_pipeline.Text ?? "", MethodRegistry.Default).ToString();
            Close();
        }
        catch (Exception e) when (e is FormatException or ArgumentException) { await Ui.ErrorAsync(e.Message); }
    }
}
