using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Core.Distributed;
using Osmium.Core.Text;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Pages.Parts;
using Osmium.Ui.Settings;
using Osmium.Ui.Shell;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Pages;

/// <summary>
/// The Cluster page: the cluster key (masked; Show and Copy fetch the saved key from the tray process only when asked),
/// whether this PC lends its CPU and how that goes, and the workers found on this network. The tray process saves the
/// key, runs the worker and searches for workers; this window opens no network connection. Every member here is part
/// of what the shell, the host and the self-test call; each completes once the page shows the result.
/// </summary>
[LayoutStrict]
public partial class ClusterPage : UserControl, IUnsavedChanges, IPage
{
    internal const string Lede = "PCs that share the same key can split compression work. Workers receive file contents (never names or passwords). "
        + "Workers are refused if they run a different engine version; every remote result is re-verified here.";

    private readonly PageHeader _header = new() { Title = "Cluster", Lede = Lede };
    private readonly SecretBox _key = new();
    private readonly Button _show = new() { Content = "Show", MinWidth = 72 };
    private readonly Button _copy, _generate, _save;
    private readonly TextBlock _keyNote = PageParts.Caption("PCs that use the same key can work together.");
    private readonly CheckBox _lend = new() { Content = "Lend this PC to the cluster" };
    private readonly TextBlock _localText;
    private readonly Avalonia.Controls.Shapes.Ellipse _localDot;
    private readonly OsmiumList _workers = new() { ListName = "Workers", Height = 220 };
    private readonly Button _find;
    private readonly TextBlock _found = PageParts.Caption();
    private readonly Action<string> _keySetByCode;

    /// <summary>The box holds a key typed, pasted or generated here and not saved yet.</summary>
    private bool _keyEdited;
    /// <summary>The saved key as last fetched for Show or Copy (dropped when the page is left).</summary>
    private string? _revealed;
    private bool _syncingLend, _finding;
    private IDisposable? _dotInk, _textInk;

    public ClusterPage() : this(HostLink.Offline()) { }

    public ClusterPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
        Styles.Add(PageStyles.CompactScrollBars());

        // The key card.
        _key.Bind(TextBox.FontFamilyProperty, _key.GetResourceObservable("FontMono"));
        AutomationProperties.SetName(_key, "Cluster key");
        _keySetByCode = SettingsRenderer.OnEdited(_key, _ => { _keyEdited = true; UpdateKey(); });
        _key.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _ = SaveKeyAsync(); e.Handled = true; } };
        AutomationProperties.SetName(_show, "Show the cluster key");
        _show.Click += async (_, _) => await ToggleShowAsync();
        _copy = PageParts.Button("Copy", () => _ = CopyAsync(), name: "Copy the cluster key");
        _generate = PageParts.Button("Generate", GenerateKey, name: "Generate a new cluster key");
        _save = PageParts.Button("Save", () => _ = SaveKeyAsync(), primary: true, name: "Save the cluster key");
        var keyRow = new DockPanel();
        var keyButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 0, 0, 0), Children = { _show, _copy } };
        DockPanel.SetDock(keyButtons, Dock.Right);
        keyRow.Children.Add(keyButtons);
        keyRow.Children.Add(_key);
        var keyActions = PageParts.Row(_generate, _save);
        var keyCard = PageParts.Card("Cluster key", new StackPanel { Spacing = 12, Children = { keyRow, _keyNote, keyActions } });

        // This PC.
        AutomationProperties.SetName(_lend, "Lend this PC to the cluster");
        _lend.IsCheckedChanged += async (_, _) => await LendChangedAsync();
        var status = PageParts.Dot("", Tokens.Muted, out _localText, out _localDot);
        _localText.Classes.Add("prose");
        var pcCard = PageParts.Card("This PC", new StackPanel { Spacing = 12, Children = { _lend, status } });

        // Workers.
        _find = PageParts.Button("Find workers on this network", () => _ = FindWorkersAsync());
        _workers.Columns =
        [
            new OsmiumListColumn<WorkerRow>("Name", r => r.Name, (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase), ColumnClass.Text, 180),
            new OsmiumListColumn<WorkerRow>("Address", r => r.Address, (a, b) => string.Compare(a.Address, b.Address, StringComparison.OrdinalIgnoreCase), ColumnClass.Text, 170),
            new OsmiumListColumn<WorkerRow>("Slots", r => r.Slots, (a, b) => a.SlotCount.CompareTo(b.SlotCount), ColumnClass.Number, 70),
            new OsmiumListColumn<WorkerRow>("Status", r => r.Status, (a, b) => a.Ok.CompareTo(b.Ok), ColumnClass.Flex, cell: StatusCell),
        ];
        _workers.EmptyState = new EmptyState
        {
            Glyph = "Cluster", Title = "No workers found", ActionText = "Find workers",
            Hint = $"Every PC needs the same cluster key and Lend this PC turned on, and its firewall must allow TCP {Port} and UDP {Protocol.DiscoveryPort}.",
        };
        _workers.EmptyState.ActionClick += (_, _) => _ = FindWorkersAsync();
        _found.Classes.Add("prose");
        var workersCard = PageParts.Card("Workers", new StackPanel { Spacing = 12, Children = { PageParts.Row(_find), _workers, _found } });

        var body = new StackPanel { Spacing = 16, Children = { keyCard, pcCard, workersCard } };
        var scroll = PageParts.Scroll(body);
        scroll.Padding = new Thickness(0, 0, 12, 16);
        Content = PageParts.Frame(_header, scroll);

        host.Settings.Changed += Refresh;
        host.Cluster.Changed += Refresh;
        host.ConnectionChanged += Refresh;
        DetachedFromVisualTree += (_, _) => ForgetRevealed();
        Refresh();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>An edited or generated key that is not saved.</summary>
    public bool HasUnsavedChanges => _keyEdited && (_key.Text ?? "") != (_revealed ?? "");

    internal SecretBox KeyBox => _key;
    internal OsmiumList Workers => _workers;
    internal CheckBox Lend => _lend;
    internal TextBlock LocalStatus => _localText;
    internal Button ShowButton => _show;

    private int Port => Host.Settings.Current.Cluster.WorkerPort;

    public void Activated() => Refresh();

    private void Refresh()
    {
        _header.Spec = $"Cluster · ECDH P-256 · AES-256-GCM · TCP {Port.ToString(CultureInfo.InvariantCulture)} · discovery on UDP {Protocol.DiscoveryPort.ToString(CultureInfo.InvariantCulture)}";
        var c = Host.Settings.Current.Cluster;
        _syncingLend = true;
        try
        {
            _lend.IsChecked = c.LendThisPc;
            _lend.IsEnabled = Host.Connected && (c.LendThisPc || Host.Settings.ClusterKeySet);
        }
        finally { _syncingLend = false; }
        UpdateLocal();
        UpdateKey();
    }

    private void UpdateKey()
    {
        bool set = Host.Settings.ClusterKeySet;
        _key.PlaceholderText = set && string.IsNullOrEmpty(_key.Text) ? "A key is saved. Show reveals it; typing replaces it." : "OSM1-…";
        bool online = Host.Connected;
        _save.IsEnabled = online && _keyEdited;
        AutomationProperties.SetHelpText(_save, online ? "" : new HostUnavailableException().Message);
        _copy.IsEnabled = !string.IsNullOrEmpty(_key.Text) || (set && online);
        _find.IsEnabled = online && set && !_finding;
        AutomationProperties.SetHelpText(_find, !online ? new HostUnavailableException().Message
            : !set ? "Save a cluster key first: workers only answer PCs that use the same key." : "");
    }

    /// <summary>The line of a PC that lends itself: its port and, once the tray sent them, what its worker has done.</summary>
    internal static string LendingText(int port, WorkerFigures? w) =>
        $"This PC is a worker on port {port.ToString(CultureInfo.InvariantCulture)}" + (w is null ? "."
            : string.Create(CultureInfo.InvariantCulture, $": {w.Coordinators} coordinator(s), {w.Running} running, {w.TasksDone} task(s) done, {Osmium.Desktop.Tray.TrayText.Bytes(w.BytesReceived)} received."));

    /// <summary>The status line: the worker's state, or why it does not run, as a dot plus words.</summary>
    private void UpdateLocal()
    {
        var state = Host.Cluster.State;
        bool problem = !state.Lending && state.Status is not ("Off" or "Lending this PC") && !state.Status.StartsWith("Not lending this PC: no cluster key", StringComparison.Ordinal);
        string text = state.Lending ? LendingText(Port, state.Worker)
            : problem ? state.Status
            : !Host.Settings.ClusterKeySet ? "This PC is not lending its CPU. Save a cluster key first."
            : "This PC is not lending its CPU. Turn on \"Lend this PC to the cluster\" to start the worker.";
        _localText.Text = text;
        string token = state.Lending ? Tokens.Live : problem ? Tokens.Danger : Tokens.Muted;
        _dotInk?.Dispose();
        _textInk?.Dispose();
        _dotInk = _localDot.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, _localDot.GetResourceObservable(token));
        _textInk = problem ? _localText.Bind(TextBlock.ForegroundProperty, _localText.GetResourceObservable(Tokens.Danger)) : null;
        AutomationProperties.SetName((Control)_localText.Parent!, (state.Lending ? "Lending: " : problem ? "Problem: " : "Not lending: ") + text);
    }

    // ------------------------------------------------------------------ the key

    /// <summary>Puts a new random key in the box, shown so it can be read and copied; Save stores it.</summary>
    public void GenerateKey() => _ = GenerateKeyAsync();

    private async Task GenerateKeyAsync()
    {
        if ((!string.IsNullOrEmpty(_key.Text) || Host.Settings.ClusterKeySet)
            && !await Ui.ConfirmAsync("Replace the current key? Other PCs will need the new key.")) return;
        using var key = ClusterKey.Generate();
        _key.Text = key.ToString();
        _keyEdited = true;
        SetShown(true);
        UpdateKey();
    }

    private async Task ToggleShowAsync()
    {
        bool show = !_key.Reveal;
        if (show && !await FetchSavedAsync()) return;
        SetShown(show);
    }

    private void SetShown(bool shown)
    {
        _key.Reveal = shown;
        _show.Content = shown ? "Hide" : "Show";
        AutomationProperties.SetName(_show, shown ? "Hide the cluster key" : "Show the cluster key");
        if (!shown && !_keyEdited) ForgetRevealed();
    }

    /// <summary>Fetches the saved key into an empty box (not an edit); false when it could not be fetched.</summary>
    private async Task<bool> FetchSavedAsync()
    {
        if (!string.IsNullOrEmpty(_key.Text) || _keyEdited || !Host.Settings.ClusterKeySet) return true;
        try { _revealed = await Host.Cluster.RevealKeyAsync(); }
        catch (HostUnavailableException e) { await Ui.ErrorAsync(e.Message, "Cluster key"); return false; }
        if (string.IsNullOrEmpty(_key.Text))
        {
            _keySetByCode(_revealed);
            _key.Text = _revealed;
        }
        UpdateKey();
        return true;
    }

    /// <summary>Drops a fetched key from the box (Show turned off, the page left); a key edited here stays.</summary>
    private void ForgetRevealed()
    {
        if (_keyEdited) return;
        _revealed = null;
        if (!string.IsNullOrEmpty(_key.Text))
        {
            _keySetByCode("");
            _key.Clear();
        }
        _key.Reveal = false;
        _show.Content = "Show";
        UpdateKey();
    }

    /// <summary>Copies the key, kept out of clipboard history and cloud sync. The only way the key leaves the box.</summary>
    private async Task CopyAsync()
    {
        if (!await FetchSavedAsync()) return;
        string key = ClusterSettings.NormalizeClusterKey(_key.Text ?? "");
        if (key.Length == 0) return;
        if (!await SecretClipboard.CopyAsync(TopLevel.GetTopLevel(this), key))
            await Ui.ErrorAsync("The clipboard is in use by another program. Try again in a moment.", "Cluster key not copied");
        if (!_key.Reveal && !_keyEdited) ForgetRevealed();
    }

    /// <summary>Saves the key in its canonical form (OSM1-XXXXX-…), however it was pasted; an empty box removes it.</summary>
    internal async Task SaveKeyAsync()
    {
        if (!_keyEdited) return;
        string key = ClusterSettings.NormalizeClusterKey(_key.Text ?? "");
        if (key.Length > 0)
        {
            string? problem = ClusterSettings.ValidateClusterKey(key);
            if (problem is null)
            {
                try { using var parsed = ClusterKey.Parse(key); key = parsed.ToString(); }
                catch (FormatException e) { problem = e.Message; }
            }
            if (problem is not null) { await Ui.ErrorAsync(problem, "Cluster key not saved"); return; }
        }
        else if (Host.Settings.ClusterKeySet && !await Ui.ConfirmAsync("Remove the cluster key? This PC then stops lending its CPU and using workers."))
            return;
        try { await Host.Cluster.SaveKeyAsync(key); }
        catch (HostUnavailableException e) { await Ui.ErrorAsync(e.Message, "Cluster key not saved"); return; }
        _keyEdited = false;
        ForgetRevealed();
        SetShown(false);
        await Ui.InfoAsync(key.Length == 0 ? "Cluster key removed." : "Cluster key saved.");
    }

    // ------------------------------------------------------------------ lending and workers

    private async Task LendChangedAsync()
    {
        if (_syncingLend) return;
        bool on = _lend.IsChecked == true;
        var working = Host.Settings.Current;
        working.Cluster.LendThisPc = on;
        ApplySettingsReply reply;
        try { reply = await Host.Settings.ApplyAsync(new SettingsChange(working, ["Cluster.LendThisPc"])); }
        catch (HostUnavailableException e) { reply = new ApplySettingsReply(false, [e.Message]); }
        if (!reply.Saved)
        {
            Refresh();
            await Ui.ErrorAsync(string.Join("\n", reply.Errors), "Setting not saved");
        }
    }

    /// <summary>One worker as the tray process reported it.</summary>
    internal sealed record WorkerRow(string Name, string Address, string Slots, int SlotCount, string Status, bool Ok);

    /// <summary>Reads the tray's line for a worker: "name — address — N slots — status" or "address — error: why".</summary>
    internal static WorkerRow ParseWorker(string line)
    {
        var parts = line.Split(" — ");
        if (parts.Length >= 4)
        {
            string slots = parts[2].Replace(" slots", "", StringComparison.Ordinal).Trim();
            int.TryParse(slots, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n);
            string status = string.Join(" — ", parts[3..]);
            return new WorkerRow(DisplayText.Escape(parts[0]), DisplayText.Escape(parts[1]), slots, n, DisplayText.Escape(status),
                status.StartsWith("OK", StringComparison.Ordinal));
        }
        if (parts.Length >= 2)
            return new WorkerRow("", DisplayText.Escape(parts[0]), "", 0, DisplayText.Escape(string.Join(" — ", parts[1..])), false);
        return new WorkerRow("", "", "", 0, DisplayText.Escape(line), false);
    }

    private static Control StatusCell(WorkerRow r)
    {
        var cell = PageParts.Dot(r.Status, r.Ok ? Tokens.Success : Tokens.Danger, out var text, out _);
        text.TextWrapping = TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Classes.Add("user");
        ToolTip.SetTip(cell, r.Status);
        cell.Margin = new Thickness(8, 0);
        cell.VerticalAlignment = VerticalAlignment.Center;
        return cell;
    }

    /// <summary>Asks the tray process to look for workers with the saved key and check each; completes once they are listed.</summary>
    internal async Task FindWorkersAsync()
    {
        if (!Host.Settings.ClusterKeySet)
        {
            await Ui.InfoAsync("Save a cluster key first: workers only answer PCs that use the same key.");
            return;
        }
        _finding = true;
        UpdateKey();
        _found.Text = "Looking for workers…";
        IReadOnlyList<string> lines;
        try { lines = await Host.Cluster.FindWorkersAsync(); }
        catch (HostUnavailableException e) { _found.Text = e.Message; return; }
        finally { _finding = false; UpdateKey(); }
        var rows = lines.Select(ParseWorker).ToList();
        _workers.ItemsSource = rows;
        int ok = rows.Count(r => r.Ok);
        _found.Text = rows.Count == 0
            ? $"No workers answered. Every PC must use the same cluster key as this one and have \"Lend this PC\" turned on, and its firewall must allow TCP {Port} and UDP {Protocol.DiscoveryPort}."
            : $"{rows.Count} worker(s) listed, {ok} authenticated." + (ok < rows.Count ? " The others show why they failed, for example a different cluster key or Osmium version." : "");
        if (_keyEdited) _found.Text += " The search used the saved key, not the one in the box.";
    }
}
