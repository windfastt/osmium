using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using Osmium.Core.Text;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Pages.Parts;
using Osmium.Ui.Shell;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Pages;

/// <summary>
/// The Rules &amp; patches page: rules.json as a list and as JSON to edit, a path to test against it, and Save, which
/// the tray process checks and writes. The list follows the editor as it is typed. When rules.json changes while the
/// editor holds unsaved edits (the Lab or the Compress page saved a rule), the page says so and nothing is dropped
/// without asking. Every member here is part of what the shell, the host and the self-test call; each completes once
/// the page shows the result.
/// </summary>
[LayoutStrict]
public partial class RulesPage : UserControl, IUnsavedChanges, IPage
{
    internal const string Lede = "Rules apply per file: force or forbid pipelines, override parameters (\"lzma.dict\": \"256M\"), store, exclude, "
        + "or give a file its own block. Later and higher-priority rules win; forbids always apply.";

    private readonly PageHeader _header = new() { Title = "Rules & patches", Lede = Lede };
    private readonly OsmiumList _list = new() { ListName = "Rules" };
    private readonly TextBox _json = new()
    {
        AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.NoWrap, Classes = { "code" },
        VerticalContentAlignment = VerticalAlignment.Top,
    };
    private readonly Tag _unsaved = new() { Text = "Unsaved", Kind = TagKind.Warning, IsVisible = false };
    private readonly TextBlock _parse = new() { Classes = { "prose" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Banner _changed = new() { Kind = BannerKind.Warning, ActionText = "Reload" };
    private readonly DockPanel _changedRow = new() { IsVisible = false };
    private readonly Button _keep;
    private readonly TextBox _testPath = new() { PlaceholderText = "for example photos/raw/img001.bmp" };
    private readonly TextBlock _testResult = new() { Classes = { "prose" }, TextWrapping = TextWrapping.Wrap };
    private readonly Button _save;
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly Action<string> _setByCode;

    /// <summary>rules.json as last loaded or saved here: the editor holds unsaved edits when its text differs.</summary>
    private string _loaded = "";
    /// <summary>The rule ids of <see cref="_loaded"/>.</summary>
    private HashSet<string> _loadedIds = new(StringComparer.Ordinal);
    private bool _loadedOnce;

    public RulesPage() : this(HostLink.Offline()) { }

    public RulesPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
        Styles.Add(PageStyles.CompactScrollBars());
        Styles.Add(CodeBoxStyles());

        var reload = PageParts.Button("Reload", () => _ = ReloadAsync(ask: true));
        var validate = PageParts.Button("Validate", () => _ = ValidateAsync());
        var example = PageParts.Button("Add example", AddExample);
        _save = PageParts.Button("Save", () => _ = SaveAsync(), primary: true, name: "Save rules.json");
        var toolbar = PageParts.Row(reload, validate, example, _save);
        toolbar.Margin = new Thickness(0, 0, 0, 16);

        _list.Columns =
        [
            new OsmiumListColumn<RuleRow>("Id", r => r.Id, (a, b) => string.Compare(a.Id, b.Id, StringComparison.CurrentCultureIgnoreCase), ColumnClass.Text, 150),
            new OsmiumListColumn<RuleRow>("On", r => r.On ? "on" : "off", (a, b) => a.On.CompareTo(b.On), ColumnClass.Text, 50),
            new OsmiumListColumn<RuleRow>("Priority", r => r.Priority.ToString(CultureInfo.CurrentCulture), (a, b) => a.Priority.CompareTo(b.Priority), ColumnClass.Number, 80),
            new OsmiumListColumn<RuleRow>("Match", r => r.Match, (a, b) => string.Compare(a.Match, b.Match, StringComparison.CurrentCulture), ColumnClass.Flex),
            new OsmiumListColumn<RuleRow>("Action", r => r.Action, (a, b) => string.Compare(a.Action, b.Action, StringComparison.CurrentCulture), ColumnClass.Text, 240),
        ];
        _list.EmptyState = new EmptyState
        {
            Glyph = "Rules", Title = "No rules yet", ActionText = "Add example",
            Hint = "Rules apply per file: force or forbid pipelines,\noverride parameters, store or exclude. Add the example to start.",
        };
        _list.EmptyState.ActionClick += (_, _) => AddExample();
        var listCard = PageParts.Card("Rules", _list);

        _json.Bind(TextBox.FontFamilyProperty, _json.GetResourceObservable("FontMono"));
        _json.Bind(TextBox.FontSizeProperty, _json.GetResourceObservable("SizeMono"));
        ScrollViewer.SetHorizontalScrollBarVisibility(_json, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(_json, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_json, "Rules file (JSON)");
        _setByCode = Settings.SettingsRenderer.OnEdited(_json, _ => { _typing.Stop(); _typing.Start(); UpdateUnsaved(); });
        _typing.Tick += (_, _) => { _typing.Stop(); RefreshList(); };
        _parse.Bind(TextBlock.ForegroundProperty, _parse.GetResourceObservable(Tokens.Danger));
        var editor = new DockPanel();
        DockPanel.SetDock(_parse, Dock.Bottom);
        _parse.Margin = new Thickness(0, 8, 0, 0);
        editor.Children.Add(_parse);
        editor.Children.Add(_json);
        var editorCard = PageParts.Card("Rules file (JSON)", editor, _unsaved);

        // The split: the list above the editor, resizable between them; the page scrolls when the window is short.
        var split = new Grid { RowDefinitions = new RowDefinitions("250,12,*"), Height = 600 };
        split.RowDefinitions[0].MinHeight = 200;
        split.RowDefinitions[2].MinHeight = 200;
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Rows, Height = 4, Margin = new Thickness(0, 4), Background = Brushes.Transparent };
        AutomationProperties.SetName(splitter, "Resize the rules list and the editor");
        Grid.SetRow(splitter, 1);
        Grid.SetRow(editorCard, 2);
        split.Children.AddRange([listCard, splitter, editorCard]);

        // Test a path.
        AutomationProperties.SetName(_testPath, "Path to test");
        _testPath.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _ = ExplainAsync(); e.Handled = true; } };
        var explain = PageParts.Button("Explain", () => _ = ExplainAsync());
        var testRow = new DockPanel();
        DockPanel.SetDock(explain, Dock.Right);
        explain.Margin = new Thickness(8, 0, 0, 0);
        testRow.Children.AddRange([explain, _testPath]);
        _testResult.Classes.Add("user");
        var testCard = PageParts.Card("Test a path", new StackPanel { Spacing = 8, Children = { testRow, _testResult } });
        testCard.Margin = new Thickness(0, 16, 0, 0);

        // rules.json changed while the editor holds edits: Reload, or keep editing (Save asks before it drops anything).
        _keep = new Button { Content = "Keep editing", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _keep.Click += (_, _) => _changedRow.IsVisible = false;
        _changed.ActionClick += (_, _) => _ = ReloadAsync(ask: false);
        _changed.IsVisible = true;
        DockPanel.SetDock(_keep, Dock.Right);
        _changedRow.Children.AddRange([_keep, _changed]);
        _changedRow.Margin = new Thickness(0, 0, 0, 12);
        var top = new StackPanel { Children = { toolbar, _changedRow } };

        var body = new StackPanel { Children = { top, split, testCard } };
        var scroll = PageParts.Scroll(body);
        scroll.Padding = new Thickness(0, 0, 12, 16);
        Content = PageParts.Frame(_header, scroll);

        host.ConnectionChanged += UpdateUnsaved;
        DetachedFromVisualTree += (_, _) => _typing.Stop();
        UpdateUnsaved();
        UpdateSpec(null);
        _ = ReloadAsync(ask: false);
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>The editor holds text that is not in rules.json.</summary>
    public bool HasUnsavedChanges => _loadedOnce && (_json.Text ?? "") != _loaded;

    internal TextBox Editor => _json;
    internal OsmiumList List => _list;
    internal Banner ChangedBanner => _changed;
    internal Control ChangedNotice => _changedRow;
    internal TextBlock ParseStatus => _parse;
    internal TextBlock TestResult => _testResult;
    internal TextBox TestPath => _testPath;

    /// <summary>Completes once the first load from rules.json is shown.</summary>
    internal Task FirstLoad => _firstLoad.Task;
    private readonly TaskCompletionSource _firstLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Shows rules.json again when the editor holds no edits; with edits, says that it changed.</summary>
    public void Activated() => _ = CheckDiskAsync();

    private static Styles CodeBoxStyles()
    {
        // The JSON editor keeps the Code background when hovered and focused.
        var styles = new Styles();
        foreach (var state in new[] { "", ":pointerover", ":focus" })
        {
            styles.Add(new Style(x => (state switch
            {
                ":pointerover" => x.OfType<TextBox>().Class("code").Class(":pointerover"),
                ":focus" => x.OfType<TextBox>().Class("code").Class(":focus"),
                _ => x.OfType<TextBox>().Class("code"),
            }).Template().OfType<Border>().Name("PART_BorderElement"))
            {
                Setters = { new Setter(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Tokens.Code)) },
            });
        }
        styles.Add(new Style(x => x.OfType<TextBox>().Class("code")) { Setters = { new Setter(TextBox.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Tokens.Code)) } });
        return styles;
    }

    // ------------------------------------------------------------------ loading and parsing

    private void SetEditor(string text)
    {
        _setByCode(text);
        _json.Text = text;
    }

    private async Task<string?> LoadDiskAsync()
    {
        try { return await Host.Rules.LoadAsync(); }
        catch (HostUnavailableException) { return null; }
    }

    /// <summary>Loads rules.json into the editor (asking first when it holds edits and <paramref name="ask"/>).</summary>
    internal async Task ReloadAsync(bool ask)
    {
        if (ask && HasUnsavedChanges && !await Ui.ConfirmAsync("Discard your unsaved changes and reload rules.json?")) return;
        string text = await LoadDiskAsync() ?? (_loadedOnce ? _loaded : new RuleSet().ToJson());
        _loaded = text;
        _loadedIds = Ids(text);
        _loadedOnce = true;
        SetEditor(text);
        _changedRow.IsVisible = false;
        RefreshList();
        UpdateUnsaved();
        _firstLoad.TrySetResult();
    }

    /// <summary>rules.json changed on disk: reload when there are no edits here, else say so.</summary>
    internal async Task CheckDiskAsync()
    {
        if (!_loadedOnce) return;
        if (await LoadDiskAsync() is not { } disk || disk == _loaded) return;
        if (!HasUnsavedChanges) { await ReloadAsync(ask: false); return; }
        _changed.Text = "rules.json changed since it was loaded here (the Lab or the Compress page can add rules). Reload shows the file and drops your edits; Save asks before it drops the new rules.";
        _changedRow.IsVisible = true;
    }

    private static HashSet<string> Ids(string json) =>
        TryParse(json, out var rs, out _) ? rs!.Rules.Select(r => r.Id).ToHashSet(StringComparer.Ordinal) : new(StringComparer.Ordinal);

    /// <summary>Parses the document; on failure the reason (where the JSON is invalid, or which rule is empty).</summary>
    internal static bool TryParse(string json, out RuleSet? rules, out string? error)
    {
        rules = null;
        error = null;
        try
        {
            using (var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }))
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (!p.Name.Equals("rules", StringComparison.OrdinalIgnoreCase) || p.Value.ValueKind != JsonValueKind.Array) continue;
                        int i = 0;
                        foreach (var r in p.Value.EnumerateArray())
                        {
                            i++;
                            if (r.ValueKind != JsonValueKind.Object) { error = $"Rule {i} is not an object."; return false; }
                            foreach (var f in r.EnumerateObject())
                                if (f.Value.ValueKind == JsonValueKind.Null && (f.Name.Equals("match", StringComparison.OrdinalIgnoreCase) || f.Name.Equals("actions", StringComparison.OrdinalIgnoreCase) || f.Name.Equals("id", StringComparison.OrdinalIgnoreCase)))
                                { error = $"Rule {i}: \"{f.Name}\" is null."; return false; }
                        }
                    }
            }
            rules = RuleSet.Parse(json, RuleSet.LayerGlobal);
            return true;
        }
        catch (Exception e) when (e is JsonException or FormatException) { error = e.Message; return false; }
    }

    // ------------------------------------------------------------------ the list

    internal sealed record RuleRow(string Id, bool On, int Priority, string Match, string Action);

    private void RefreshList()
    {
        string text = _json.Text ?? "";
        if (!TryParse(text, out var rs, out var error))
        {
            _parse.Text = "The JSON does not parse, so the list shows the last version that did: " + error;
            _parse.IsVisible = true;
            return;
        }
        _parse.IsVisible = false;
        var rows = rs!.Rules.Select(r =>
        {
            var m = r.Match;
            string match = string.Join("; ", new[]
            {
                m.Path, m.Globs is { Length: > 0 } ? string.Join(",", m.Globs) : null, m.Regex,
                m.Extensions is { Length: > 0 } ? "ext " + string.Join(",", m.Extensions) : null,
                m.Kinds is { Length: > 0 } ? "kind " + string.Join(",", m.Kinds) : null,
                m.MinSize is not null || m.MaxSize is not null ? $"size {m.MinSize}..{m.MaxSize}" : null,
            }.Where(x => x is not null));
            var a = r.Actions;
            string action = string.Join("; ", new[]
            {
                a.Exclude == true ? "exclude" : null, a.Store == true ? "store" : null, a.Pipeline,
                a.Solid is not null ? "solid=" + a.Solid : null,
                a.ForbidCodecs is { Length: > 0 } ? "no " + string.Join(",", a.ForbidCodecs) : null,
                a.ForbidFilters is { Length: > 0 } ? "no " + string.Join(",", a.ForbidFilters) : null,
                a.Params is { Count: > 0 } ? string.Join(",", a.Params.Select(kv => kv.Key + "=" + kv.Value)) : null,
            }.Where(x => x is not null));
            return new RuleRow(DisplayText.Escape(r.Id), r.Enabled, r.Priority, DisplayText.Escape(match), DisplayText.Escape(action));
        }).ToList();
        _list.ItemsSource = rows;
        UpdateSpec(rows);
    }

    private void UpdateSpec(IReadOnlyList<RuleRow>? rows) =>
        _header.Spec = rows is null ? "Rules · rules.json" : $"Rules · {rows.Count} rules · {rows.Count(r => r.On)} on · rules.json";

    private void UpdateUnsaved()
    {
        _unsaved.IsVisible = HasUnsavedChanges;
        _save.IsEnabled = Host.Connected;
        AutomationProperties.SetHelpText(_save, Host.Connected ? "Checks the rules and writes rules.json." : new HostUnavailableException().Message);
    }

    // ------------------------------------------------------------------ actions

    private async Task ValidateAsync()
    {
        if (!TryParse(_json.Text ?? "", out var rs, out var error)) { await Ui.ErrorAsync("Invalid JSON: " + error); return; }
        RefreshList();
        var problems = rs!.Check(MethodRegistry.Default);
        if (problems.Count == 0) await Ui.InfoAsync($"All {rs.Rules.Count} rule(s) are valid.");
        else await Ui.ErrorAsync(string.Join("\n", problems));
    }

    /// <summary>Checks the rules and has the tray process write rules.json. Asks first when the rules have problems, and
    /// when rules.json gained rules since it was loaded here that the editor does not have (saving would drop them).</summary>
    internal async Task SaveAsync()
    {
        string text = _json.Text ?? "";
        if (!TryParse(text, out var rs, out var error)) { await Ui.ErrorAsync("Invalid JSON: " + error, "Rules not saved"); return; }
        var problems = rs!.Check(MethodRegistry.Default);
        if (problems.Count > 0 && !await Ui.ConfirmAsync("There are problems:\n" + string.Join("\n", problems) + "\n\nSave anyway?")) return;
        if (await LoadDiskAsync() is { } disk && disk != _loaded)
        {
            var mine = rs.Rules.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            var added = Ids(disk).Where(id => !_loadedIds.Contains(id) && !mine.Contains(id)).ToList();
            if (added.Count > 0 && !await Ui.ConfirmAsync(
                    "rules.json gained these rules since it was loaded here: " + string.Join(", ", added.Select(s => DisplayText.Escape(s)))
                    + ".\n\nSaving writes the editor's rules and drops them. Save anyway?", "Rules changed elsewhere"))
                return;
        }
        string? reason;
        try { reason = await Host.Rules.SaveAsync(text); }
        catch (HostUnavailableException e) { reason = e.Message; }
        if (reason is not null) { await Ui.ErrorAsync(reason, "Rules not saved"); return; }
        _loaded = text;
        _loadedIds = rs.Rules.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        _changedRow.IsVisible = false;
        RefreshList();
        UpdateUnsaved();
    }

    /// <summary>Appends the example rule to the editor (not saved), with an id no other rule has. Leaves the editor as it
    /// is when its JSON does not parse.</summary>
    public void AddExample()
    {
        if (!TryParse(_json.Text ?? "", out var rs, out var error))
        {
            _ = Ui.ErrorAsync("The example was not added because the JSON does not parse: " + error);
            return;
        }
        var ids = rs!.Rules.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        string id = "example-logs";
        for (int n = 2; ids.Contains(id); n++) id = "example-logs-" + n.ToString(CultureInfo.InvariantCulture);
        rs.Rules.Add(new Rule
        {
            Id = id, Description = "Big log files: PPMd with a long context",
            Match = new RuleMatch { Globs = ["**/*.log"], MinSize = 1 << 20 },
            Actions = new RuleActions { Params = new() { ["ppmd.order"] = "16", ["lzma.dict"] = "256M" } },
        });
        _json.Text = rs.ToJson();
        RefreshList();
        UpdateUnsaved();
    }

    /// <summary>Shows which rules of the editor's document apply to the typed path.</summary>
    internal async Task ExplainAsync()
    {
        string path = (_testPath.Text ?? "").Trim();
        if (path.Length == 0) return;
        if (!TryParse(_json.Text ?? "", out var rs, out var error)) { await Ui.ErrorAsync("Invalid JSON: " + error); return; }
        var all = RuleSet.Combine(RuleSet.BuiltIn(), rs);
        var e = all.Resolve(path.Replace('\\', '/'), long.MaxValue / 2, null, MethodRegistry.Default);
        _testResult.Text = e.Provenance.Count == 0 && !e.Any
            ? "No rule matches (kind-based rules need file analysis and are not shown here)."
            : DisplayText.Message(string.Join("  ·  ", e.Provenance.Concat(e.ForbidCodecs.Select(c => "forbid " + c)).Concat(e.ForbidFilters.Select(f => "forbid " + f))));
    }
}
