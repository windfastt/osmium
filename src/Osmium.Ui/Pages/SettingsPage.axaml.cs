using System.Collections;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Text;
using Osmium.Desktop.Watch;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Pages.Parts;
using Osmium.Ui.Settings;
using Osmium.Ui.Shell;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Pages;

/// <summary>
/// The Settings page: the categories on the left, the search box and the More menu on top, the settings of the chosen
/// category (or the search's matches) in cards, and the unsaved bar at the bottom while there are edits. The page edits
/// a copy; Apply sends only the edited settings to the tray process, which saves them on top of what it holds. A
/// setting saved elsewhere meanwhile shows up here unless it was edited here too. Every member here is part of what the
/// shell, the host and the self-test call; each completes once the page shows the result.
/// </summary>
[LayoutStrict]
public partial class SettingsPage : UserControl, IUnsavedChanges, IPage
{
    internal const string ExperimentalBanner = "Experimental features may take days, use many GB of RAM, or produce archives that need this exact Osmium version's experimental support. Archives made with them are flagged.";
    private const string ClusterKeyKey = "Cluster.ClusterKey";

    private readonly PageHeader _header = new() { Title = "Settings", Lede = "Every option Osmium has. Changes take effect when you apply them." };
    private readonly TextBlock _savedNote = new() { Text = "Saved", Classes = { "caption" }, IsVisible = false, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly ListBox _categories = new() { Classes = { "rail" }, Width = 200 };
    private readonly TextBox _search = new() { PlaceholderText = "Search settings (Ctrl+F)" };
    private readonly Button _more = new();
    private readonly SettingsRenderer _renderer = new();
    private readonly StackPanel _content = new() { Spacing = 16 };
    private readonly ScrollViewer _scroll;
    private readonly Border _unsavedBar = new() { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 12, 0, 0), IsVisible = false };
    private readonly Button _apply = PageParts.Button("Apply", () => { }, primary: true);
    private readonly TextBlock _applyBlocked = PageParts.Caption();
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _savedTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Banner _loadProblems = new() { Kind = BannerKind.Warning, Live = true, IsVisible = false, Margin = new Thickness(0, 0, 12, 16) };
    private readonly Card _watchCard;
    private readonly OsmiumList _watchList = new() { ListName = "Watched folders", MinHeight = 160, Height = 200 };

    /// <summary>The copy being edited. Only the settings in <see cref="_edited"/> are sent.</summary>
    private OsmiumSettings _working;
    /// <summary>The settings as last received from the tray process.</summary>
    private OsmiumSettings _saved;
    /// <summary>Keys of the settings changed here since the last Apply or Revert (see <see cref="SettingsEdits"/>).</summary>
    private readonly HashSet<string> _edited = new(StringComparer.Ordinal);
    private List<SettingDescriptor> _all = [];
    private bool _applying;

    public SettingsPage() : this(HostLink.Offline()) { }

    public SettingsPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
        _saved = host.Settings.Current;
        _working = _saved.Clone();

        foreach (var (name, _, _, description) in SettingReflector.Categories(_working))
        {
            var item = new ListBoxItem { Content = new TextBlock { Text = name }, Tag = name };
            AutomationProperties.SetName(item, name);
            if (description is not null) AutomationProperties.SetHelpText(item, description);
            _categories.Items.Add(item);
        }
        AutomationProperties.SetName(_categories, "Settings categories");
        _categories.SelectionChanged += (_, _) =>
        {
            if (_categories.SelectedItem is null) return;
            _search.Text = "";
            RenderNow();
        };
        AutomationProperties.SetName(_search, "Search settings");
        _searchDelay.Tick += (_, _) => RenderNow();
        _search.TextChanged += (_, _) => { _searchDelay.Stop(); _searchDelay.Start(); };
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !string.IsNullOrEmpty(_search.Text)) { _search.Text = ""; RenderNow(); e.Handled = true; }
            else if (e.Key == Key.Enter) { RenderNow(); e.Handled = true; }
        };
        _savedTimer.Tick += (_, _) => { _savedTimer.Stop(); _savedNote.IsVisible = false; };

        var menu = new MenuFlyout();
        menu.Items.Add(MenuItem("Restore defaults…", () => _ = RestoreDefaultsAsync()));
        menu.Items.Add(MenuItem("Repair Explorer integration", () => _ = RepairAsync()));
        menu.Items.Add(MenuItem("About Osmium…", () => _ = AboutAsync()));
        _more.Flyout = menu;
        var chevron = new Icon { Kind = "ChevronDown", Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
        chevron.Bind(Icon.ForegroundProperty, chevron.GetResourceObservable(Tokens.Text));
        _more.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = "More" }, chevron } };
        AutomationProperties.SetName(_more, "More");

        _renderer.Changed += d => MarkEdited(d.Key);
        _renderer.RejectedChanged += UpdateUnsaved;
        _renderer.SecretIsSet = d => d.Key == ClusterKeyKey && Host.Settings.ClusterKeySet && !_edited.Contains(ClusterKeyKey);
        _renderer.RevealSecret = async d =>
        {
            if (d.Key != ClusterKeyKey || !Host.Connected) return null;
            try { return await Host.Cluster.RevealKeyAsync(); }
            catch (HostUnavailableException) { return null; }
        };

        _watchCard = BuildWatchCard();

        // The top row: search and More.
        // The search box stretches up to 360 DIPs; More stays at the right end.
        var top = new Grid { Margin = new Thickness(0, 0, 12, 16), ColumnDefinitions = new ColumnDefinitions("*,*,Auto") };
        top.ColumnDefinitions[0].MaxWidth = 360;
        _more.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_more, 2);
        top.Children.Add(_search);
        top.Children.Add(_more);

        _content.Children.Add(_renderer);
        _content.Children.Add(_watchCard);
        _scroll = PageParts.Scroll(_content);
        _scroll.Padding = new Thickness(0, 0, 12, 16);

        // The unsaved bar.
        var revert = PageParts.Button("Revert", Revert);
        _apply.Click += (_, _) => _ = ApplyAsync();
        var words = new TextBlock { Text = "You have unsaved changes", Classes = { "strong" }, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { revert, _apply } };
        var barRow = new DockPanel { Children = { buttons, new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { words, _applyBlocked } } } };
        DockPanel.SetDock(buttons, Dock.Right);
        buttons.Margin = new Thickness(12, 0, 0, 0);
        _unsavedBar.Child = barRow;
        _unsavedBar.Bind(Border.BorderBrushProperty, _unsavedBar.GetResourceObservable(Tokens.LineSoft));
        _unsavedBar.Bind(Border.BackgroundProperty, _unsavedBar.GetResourceObservable(Tokens.Page));
        AutomationProperties.SetName(_unsavedBar, "You have unsaved changes");
        AutomationProperties.SetLiveSetting(_unsavedBar, AutomationLiveSetting.Polite);

        var right = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(_loadProblems, Dock.Top);
        DockPanel.SetDock(_unsavedBar, Dock.Bottom);
        right.Children.Add(top);
        right.Children.Add(_loadProblems);
        right.Children.Add(_unsavedBar);
        right.Children.Add(_scroll);

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        _categories.Margin = new Thickness(-4, -4, 20, 0);
        _categories.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(right, 1);
        body.Children.Add(_categories);
        body.Children.Add(right);

        var headerRow = new DockPanel { Children = { _savedNote, _header } };
        DockPanel.SetDock(_savedNote, Dock.Right);
        _header.Spec = SpecLine();
        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 16) };
        headerRow.Margin = new Thickness(0, 0, 0, 16);
        DockPanel.SetDock(headerRow, Dock.Top);
        root.Children.Add(headerRow);
        root.Children.Add(body);
        Content = root;

        Styles.Add(PageStyles.CompactScrollBars());
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control)) { _search.Focus(); _search.SelectAll(); e.Handled = true; }
        };

        host.Settings.Changed += OnSettingsChanged;
        host.ConnectionChanged += UpdateUnsaved;
        host.WatchFolders.Changed += FillWatch;
        DetachedFromVisualTree += (_, _) => { _searchDelay.Stop(); _savedTimer.Stop(); };
        _categories.SelectedIndex = 0;
        ShowLoadProblems();
        UpdateUnsaved();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>The categories' names, in their order.</summary>
    public IReadOnlyList<string> CategoryNames => _categories.Items.OfType<ListBoxItem>().Select(i => (string)i.Tag!).ToList();

    /// <summary>The category shown now.</summary>
    internal string Category => (_categories.SelectedItem as ListBoxItem)?.Tag as string ?? "General";

    /// <summary>Shows the category called <paramref name="name"/>; completes once it is shown.</summary>
    public Task ShowCategory(string name)
    {
        var item = _categories.Items.OfType<ListBoxItem>().FirstOrDefault(i => (string)i.Tag! == name);
        if (item is not null)
        {
            if (!ReferenceEquals(_categories.SelectedItem, item)) _categories.SelectedItem = item;
            else { _search.Text = ""; RenderNow(); }
        }
        return Task.CompletedTask;
    }

    /// <summary>Searches the settings as typing in the box does; completes once the matches are shown.</summary>
    internal Task Search(string text)
    {
        _search.Text = text;
        RenderNow();
        return Task.CompletedTask;
    }

    /// <summary>Edits held here: changed settings and rejected input, which Apply would refuse.</summary>
    public bool HasUnsavedChanges => _edited.Count > 0 || _renderer.RejectedKeys.Count > 0;

    /// <summary>The renderer (tests).</summary>
    internal SettingsRenderer Renderer => _renderer;
    internal Border UnsavedBar => _unsavedBar;
    internal Button ApplyButton => _apply;
    internal TextBlock SavedNote => _savedNote;
    internal OsmiumList WatchList => _watchList;
    internal IReadOnlyCollection<string> EditedKeys => _edited;
    internal OsmiumSettings Working => _working;

    public void Activated() => OnSettingsChanged();

    private string SpecLine()
    {
        var all = SettingReflector.Describe(new OsmiumSettings());
        int categories = all.Select(d => d.Category).Distinct().Count();
        return $"Settings · {all.Count} options in {categories} categories";
    }

    private static MenuItem MenuItem(string header, Action click)
    {
        var m = new MenuItem { Header = header };
        m.Click += (_, _) => click();
        return m;
    }

    // ------------------------------------------------------------------ edits

    private void MarkEdited(string key)
    {
        // An edit back to the saved value is no edit.
        if (key != ClusterKeyKey && SameValue(key, _working, _saved)) _edited.Remove(key);
        else _edited.Add(key);
        UpdateUnsaved();
    }

    private void UpdateUnsaved()
    {
        bool dirty = HasUnsavedChanges;
        _unsavedBar.IsVisible = dirty;
        if (dirty) _savedNote.IsVisible = false;
        string? blocked = !Host.Connected ? new HostUnavailableException().Message : null;
        _apply.IsEnabled = blocked is null && !_applying;
        _applyBlocked.Text = blocked ?? "";
        _applyBlocked.IsVisible = blocked is not null;
        AutomationProperties.SetHelpText(_apply, blocked ?? "Saves the changed settings.");
    }

    /// <summary>
    /// The tray process pushed new settings (saved here, on the Cluster page, from the tray menu or by another Osmium
    /// window): settings not edited here take the new values, rejected input of a setting whose saved value changed is
    /// dropped, and an edit that now equals the saved value is no longer an edit.
    /// </summary>
    private void OnSettingsChanged()
    {
        ShowLoadProblems();
        var current = Host.Settings.Current;
        var before = SettingReflector.Describe(_saved).ToDictionary(d => d.Key, StringComparer.Ordinal);
        var changed = SettingReflector.Describe(current).Where(d => !before.TryGetValue(d.Key, out var b) || !Same(b.Get(), d.Get()))
            .Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
        if (!Same(_saved.Watch.Folders, current.Watch.Folders)) changed.Add(SettingsEdits.WatchFolders);
        bool keyFlip = Host.Settings.ClusterKeySet != _keySetSeen;
        _keySetSeen = Host.Settings.ClusterKeySet;
        if (changed.Count == 0 && !keyFlip && _rendered) return;
        foreach (var k in changed) _renderer.DropRejected(k);
        _working = SettingsEdits.Apply(current, _working, _edited);
        _saved = current;
        foreach (var k in _edited.Where(k => k != ClusterKeyKey && SameValue(k, _working, _saved)).ToList()) _edited.Remove(k);
        Render();
        UpdateUnsaved();
    }

    private bool _keySetSeen, _rendered;

    /// <summary>What the last load of settings.json repaired or could not use (a damaged or unreadable file, a value
    /// that could not be read, one out of range), in a warning banner at the top of the settings; hidden when nothing.
    /// It is a live region, so a screen reader announces it when it appears, and its name is the whole text.</summary>
    private void ShowLoadProblems()
    {
        var warnings = Host.Settings.Warnings;
        string text = LoadProblemsText(warnings);
        if (_loadProblems.Text != text) _loadProblems.Text = text;
        _loadProblems.IsVisible = warnings.Count > 0;
    }

    /// <summary>The banner's text: a lead line, then each warning on a line of its own, at most 20 of them.</summary>
    internal static string LoadProblemsText(IReadOnlyList<string> warnings)
    {
        if (warnings.Count == 0) return "";
        const int Most = 20;
        var lines = new List<string> { warnings.Count == 1 ? "When the settings were loaded:" : $"When the settings were loaded ({warnings.Count} notes):" };
        lines.AddRange(warnings.Take(Most).Select(w => "• " + Core.Text.DisplayText.Message(w)));
        if (warnings.Count > Most) lines.Add($"… and {warnings.Count - Most} more; the log has them all.");
        return string.Join("\n", lines);
    }

    /// <summary>The banner with the load problems; for tests and the self-test.</summary>
    internal Banner LoadProblems => _loadProblems;

    private static bool SameValue(string key, OsmiumSettings a, OsmiumSettings b)
    {
        if (key == SettingsEdits.WatchFolders) return Same(a.Watch.Folders, b.Watch.Folders);
        var x = SettingReflector.Describe(a).FirstOrDefault(d => d.Key == key);
        var y = SettingReflector.Describe(b).FirstOrDefault(d => d.Key == key);
        return x is not null && y is not null && Same(x.Get(), y.Get());
    }

    private static bool Same(object? a, object? b)
    {
        if (a is IList<WatchFolderConfig> fa && b is IList<WatchFolderConfig> fb)
            return fa.Count == fb.Count && fa.Zip(fb).All(p => p.First.Path == p.Second.Path && p.First.Profile == p.Second.Profile
                && p.First.SettleSeconds == p.Second.SettleSeconds && p.First.Enabled == p.Second.Enabled);
        if (a is IEnumerable ea and not string && b is IEnumerable eb and not string)
            return ea.Cast<object?>().SequenceEqual(eb.Cast<object?>());
        return Equals(a, b);
    }

    // ------------------------------------------------------------------ drawing

    private void RenderNow()
    {
        _searchDelay.Stop();
        Render();
    }

    private void Render()
    {
        _rendered = true;
        _all = SettingReflector.Describe(_working);
        string cat = Category;
        string query = (_search.Text ?? "").Trim();
        bool searching = query.Length > 0;
        var items = searching ? _all.Where(d => Matches(d, query)) : _all.Where(d => d.Category == cat);
        string? banner = cat == "Experimental" && !searching ? ExperimentalBanner : null;
        var empty = searching
            ? new EmptyState { Glyph = "Search", Title = "No settings match", Hint = $"Nothing matches \"{query}\". Try another word, for example tray, password or memory.", Height = 220 }
            : null;
        _renderer.Render(items, _all, () => _working.Experimental.Enabled, banner, searching, empty);
        _watchCard.IsVisible = cat == "Watch folders" && !searching;
        if (_watchCard.IsVisible) FillWatch();
        _scroll.Offset = default;
    }

    /// <summary>A search match: the setting's words, or one of its choices as shown ("Minimize to tray").</summary>
    internal static bool Matches(SettingDescriptor d, string query) =>
        d.Matches(query) || (d.ValueType.IsEnum && d.Choices is { } choices
            && choices.Any(c => Humanize.Words(c).Contains(query, StringComparison.OrdinalIgnoreCase)));

    // ------------------------------------------------------------------ watched folders

    private Card BuildWatchCard()
    {
        var on = new OsmiumListColumn<WatchFolderConfig>("On", f => f.Enabled ? "on" : "off", (a, b) => a.Enabled.CompareTo(b.Enabled), ColumnClass.Text, 60);
        _watchList.Columns =
        [
            new OsmiumListColumn<WatchFolderConfig>("Folder", f => f.Path, (a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase), ColumnClass.Flex),
            new OsmiumListColumn<WatchFolderConfig>("Profile", f => Humanize.Words(f.Profile.ToString()), (a, b) => a.Profile.CompareTo(b.Profile), ColumnClass.Text, 100),
            new OsmiumListColumn<WatchFolderConfig>("Settle (s)", f => f.SettleSeconds.ToString(System.Globalization.CultureInfo.CurrentCulture), (a, b) => a.SettleSeconds.CompareTo(b.SettleSeconds), ColumnClass.Number, 90),
            on,
            new OsmiumListColumn<WatchFolderConfig>("State", WatchState, (a, b) => string.Compare(WatchState(a), WatchState(b), StringComparison.CurrentCulture), ColumnClass.Text, 160),
        ];
        var add = PageParts.Button("Add folder…", () => _ = AddWatchFolderAsync());
        _watchList.EmptyState = new EmptyState { Glyph = "Folder", Title = "No watched folders", Hint = "Files that appear in a watched folder are compressed once they stop changing.", ActionText = "Add folder…" };
        _watchList.EmptyState.ActionClick += (_, _) => _ = AddWatchFolderAsync();
        var remove = PageParts.Button("Remove", () => EditWatch(f => _working.Watch.Folders.Remove(f)));
        var toggle = PageParts.Button("Turn on or off", () => EditWatch(f => f.Enabled = !f.Enabled));
        void Selection()
        {
            bool any = _watchList.SelectedItems.Count > 0;
            remove.IsEnabled = toggle.IsEnabled = any;
        }
        _watchList.SelectionChanged += (_, _) => Selection();
        Selection();
        var hint = PageParts.Caption("New files are compressed to an \"_osmium\" subfolder once they stop changing. The originals are kept unless "
            + "Compression → \"After a verified compression, move the originals to the Recycle Bin\" is on.");
        hint.Classes.Add("prose");
        var content = new StackPanel { Spacing = 12, Children = { PageParts.Row(add, remove, toggle), _watchList, hint } };
        var card = PageParts.Card("Watched folders", content);
        AutomationProperties.SetName(card, "Watched folders");
        return card;
    }

    private void FillWatch()
    {
        if (!_watchCard.IsVisible) return;
        _watchList.ItemsSource = _working.Watch.Folders.ToList();
    }

    private void EditWatch(Action<WatchFolderConfig> edit)
    {
        var selected = _watchList.SelectedItems.OfType<WatchFolderConfig>().ToList();
        if (selected.Count == 0) return;
        foreach (var f in selected) edit(f);
        FillWatch();
        MarkEdited(SettingsEdits.WatchFolders);
    }

    /// <summary>What the tray says a watched folder is doing (watching, or why not); empty until it says.</summary>
    internal string WatchState(WatchFolderConfig f) => Host.WatchFolders.StateOf(f.Path)?.Status ?? "";

    private async Task AddWatchFolderAsync()
    {
        if (await Ui.PickFolderAsync("Add a watched folder") is not { } folder) return;
        await AddWatchFolderAsync(folder);
    }

    /// <summary>Adds <paramref name="folder"/> to the list: refused when it is listed already, and only after asking when
    /// it lies inside a watched folder or one lies inside it.</summary>
    internal async Task AddWatchFolderAsync(string folder)
    {
        var (refusal, warning) = WatchFolderEngine.CheckNew(_working.Watch.Folders, folder);
        if (refusal is not null)
        {
            await Ui.ErrorAsync(refusal, "Folder not added");
            return;
        }
        if (warning is not null && !await Ui.AskAsync(warning + "\n\nAdd it anyway?", "Add", "Cancel", "Folder inside a watched folder"))
            return;
        _working.Watch.Folders.Add(new WatchFolderConfig { Path = folder, Profile = _working.Compression.Profile });
        FillWatch();
        MarkEdited(SettingsEdits.WatchFolders);
    }

    // ------------------------------------------------------------------ actions

    /// <summary>Sends the edited settings; the tray saves them on top of the settings it holds, so changes made
    /// elsewhere since this page was shown are kept. A refusal keeps the edits here.</summary>
    internal async Task ApplyAsync()
    {
        if (_renderer.Errors is { Count: > 0 } errors)
        {
            await Ui.ErrorAsync("Correct these settings first (they show the problem below the field):\n\n" + string.Join("\n", errors), "Settings not saved");
            return;
        }
        if (_edited.Count == 0) { UpdateUnsaved(); return; }
        var keys = _edited.ToList();
        ApplySettingsReply reply;
        _applying = true;
        UpdateUnsaved();
        try { reply = await Host.Settings.ApplyAsync(new SettingsChange(_working.Clone(), keys)); }
        catch (HostUnavailableException e) { reply = new ApplySettingsReply(false, [e.Message]); }
        finally { _applying = false; }
        if (!reply.Saved)
        {
            UpdateUnsaved();
            await Ui.ErrorAsync(string.Join("\n", reply.Errors), "Settings not saved");
            return;
        }
        foreach (var k in keys) _edited.Remove(k);
        _working = SettingsEdits.Apply(Host.Settings.Current, _working, _edited);
        _saved = Host.Settings.Current;
        _keySetSeen = Host.Settings.ClusterKeySet;
        Render();
        UpdateUnsaved();
        _savedNote.IsVisible = true;
        _savedTimer.Stop();
        _savedTimer.Start();
    }

    /// <summary>Drops every edit here and shows the saved settings again.</summary>
    internal void Revert()
    {
        _edited.Clear();
        _renderer.ClearRejected();
        _saved = Host.Settings.Current;
        _working = _saved.Clone();
        Render();
        UpdateUnsaved();
    }

    /// <summary>Puts the category shown back to its defaults in the page (Apply saves them), after asking.</summary>
    internal async Task RestoreDefaultsAsync()
    {
        string cat = Category;
        var keys = SettingsEdits.KeysOf(cat);
        string question = $"Restore the defaults for \"{cat}\"?";
        if (keys.Contains(ClusterKeyKey) && (Host.Settings.ClusterKeySet || !string.IsNullOrWhiteSpace(_working.Cluster.ClusterKey)))
            question += "\n\nThis also removes the cluster key when you click Apply. Your other PCs will then need a new key, or you will have to enter this one again.";
        if (keys.Contains(SettingsEdits.WatchFolders) && _working.Watch.Folders.Count > 0)
            question += $"\n\nThis also removes the {_working.Watch.Folders.Count} watched folder(s) from the list when you click Apply.";
        if (!await Ui.ConfirmAsync(question)) return;
        var defaults = SettingReflector.Describe(new OsmiumSettings()).ToDictionary(d => d.Key, StringComparer.Ordinal);
        foreach (var d in SettingReflector.Describe(_working).Where(d => d.Category == cat))
            d.Set(defaults[d.Key].Get());
        if (keys.Contains(SettingsEdits.WatchFolders)) _working.Watch.Folders = [];
        _renderer.ClearRejected(cat);
        foreach (var key in keys) _edited.Add(key);
        Render();
        UpdateUnsaved();
    }

    /// <summary>Writes Explorer's integration again from the saved settings (edits here are not used).</summary>
    private async Task RepairAsync()
    {
        string? problem;
        try { problem = await Host.Settings.RepairExplorerAsync(); }
        catch (HostUnavailableException e) { problem = e.Message; }
        if (problem is null) await Ui.InfoAsync("Explorer integration updated for your account.");
        else await Ui.ErrorAsync(problem);
    }

    private async Task AboutAsync()
    {
        string version = typeof(SettingsPage).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "";
        string fingerprint = await Host.EngineFingerprintAsync();
        await Ui.InfoAsync($"Osmium {Desktop.AboutInfo.DisplayVersion(version)}\nEngine {fingerprint}\n\nLicensed under MITNC-1.0: MIT terms for everyone except Anthropic, PBC and its affiliates.", "About Osmium");
    }
}
