using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Text;
using Osmium.Ui.Controls;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Settings;

/// <summary>
/// Draws settings from their <see cref="SettingDescriptor"/>s: one card per group (or one per category), a row per
/// setting with its label, tags, description and error line on the left and its editor on the right (or under the
/// label for editors that need width). Used by the Settings page and, for codec parameters, by the Tune dialog. Input a
/// setting rejects is kept with its error across renders and blocks <see cref="Errors"/>-checking callers from saving.
/// UI thread only.
/// </summary>
public sealed class SettingsRenderer : UserControl
{
    private readonly StackPanel _panel = new() { Spacing = 16 };
    private readonly List<Row> _rows = [];
    private readonly List<(Card Card, List<Row> Rows)> _cards = [];
    /// <summary>Rejected input by setting key, kept across renders: shown again with its error until corrected or
    /// discarded.</summary>
    private readonly Dictionary<string, Rejected> _rejected = new(StringComparer.Ordinal);
    private IReadOnlyList<SettingDescriptor> _all = [];
    private Func<bool> _experimentalEnabled = () => true;
    private bool _search;

    public SettingsRenderer()
    {
        Content = _panel;
    }

    /// <summary>Raised after the user changed a setting's value (the descriptor's setter has run).</summary>
    public event Action<SettingDescriptor>? Changed;

    /// <summary>Raised when rejected input appears or goes (it counts as an unsaved edit).</summary>
    public event Action? RejectedChanged;

    /// <summary>Enum choices are shown as words ("Minimize to tray") and saved as their raw names. Other choice lists
    /// (codec parameters) are shown verbatim either way.</summary>
    public bool HumanizeEnums { get; set; } = true;

    /// <summary>Rows without cards around them (the Tune dialog's parameters, which sit inside a card already).</summary>
    public bool Flat { get; set; }

    /// <summary>Fetches a secret's saved value for its Show button when the box is empty because the value was withheld
    /// (the cluster key); null when there is nothing to fetch.</summary>
    public Func<SettingDescriptor, Task<string?>>? RevealSecret { get; set; }

    /// <summary>Whether a secret has a saved value that was withheld (its empty box then says so).</summary>
    public Func<SettingDescriptor, bool>? SecretIsSet { get; set; }

    /// <summary>The rows drawn now.</summary>
    internal IReadOnlyList<Row> Rows => _rows;

    /// <summary>The cards drawn now.</summary>
    internal IReadOnlyList<Card> Cards => _cards.Select(c => c.Card).ToList();

    /// <summary>
    /// Draws <paramref name="items"/>. <paramref name="all"/> is every setting (the conditions refer to them);
    /// <paramref name="banner"/> is a warning shown first. With <paramref name="search"/>, each card names its category,
    /// and a match that its condition hides is shown disabled with the condition in words, so a search never comes back
    /// blank without saying why.
    /// </summary>
    public void Render(IEnumerable<SettingDescriptor> items, IReadOnlyList<SettingDescriptor> all, Func<bool>? experimentalEnabled = null,
        string? banner = null, bool search = false, Control? empty = null)
    {
        _all = all;
        _experimentalEnabled = experimentalEnabled ?? (() => true);
        _search = search;
        _panel.Children.Clear();
        _rows.Clear();
        _cards.Clear();
        if (banner is not null) _panel.Children.Add(new Banner { Kind = BannerKind.Warning, Text = banner });
        string? cardKey = null;
        List<Row>? current = null;
        StackPanel? rowsPanel = null;
        foreach (var d in items)
        {
            string key = (search ? d.Category : "") + "\u0001" + (d.Group ?? "");
            if (current is null || key != cardKey)
            {
                cardKey = key;
                current = [];
                rowsPanel = new StackPanel();
                string? heading = search ? (d.Group is null ? d.Category : d.Category + " · " + d.Group) : d.Group;
                var card = new Card { Content = rowsPanel, Header = heading };
                if (Flat) card.Template = new Avalonia.Controls.Templates.FuncControlTemplate<Card>((c, _) =>
                    new ContentPresenter { [!ContentPresenter.ContentProperty] = c[!ContentControl.ContentProperty] });
                AutomationProperties.SetName(card, heading ?? d.Category);
                _cards.Add((card, current));
                _panel.Children.Add(card);
            }
            var row = BuildRow(d);
            current.Add(row);
            _rows.Add(row);
            rowsPanel!.Children.Add(row.Root);
        }
        if (_rows.Count == 0 && empty is not null) _panel.Children.Add(empty);
        UpdateStates();
    }

    // ------------------------------------------------------------------ rows

    /// <summary>One drawn setting.</summary>
    internal sealed class Row(SettingDescriptor d, Grid root, Control editor, TextBlock error, TextBlock? condition)
    {
        public SettingDescriptor D { get; } = d;
        public Grid Root { get; } = root;
        public Control Editor { get; } = editor;
        public TextBlock Error { get; } = error;
        public TextBlock? Condition { get; } = condition;
        public Border? Divider { get; set; }
        /// <summary>The tag of a setting that warns when turned off: "Recommended" while on, "Caution" while off.</summary>
        public Tag? StateTag { get; set; }
    }

    private sealed record Rejected(string Label, string Category, object? Value, string Error);

    private Row BuildRow(SettingDescriptor d)
    {
        var label = new TextBlock { Text = d.Label, Classes = { "strong" }, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var title = new WrapPanel { Orientation = Orientation.Horizontal, Children = { label } };
        Tag AddTag(string text, TagKind kind)
        {
            var tag = new Tag { Text = text, Kind = kind, Margin = new Thickness(8, 2, 0, 2), VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(tag);
            return tag;
        }
        if (d.Experimental) AddTag("Experimental", TagKind.Warning);
        // A setting that is risky to turn off (verification) is recommended while on and a caution only while off.
        Tag? stateTag = null;
        if (d.Dangerous && d.WarnWhenOff && d.ValueType == typeof(bool)) stateTag = AddTag("Recommended", TagKind.Success);
        else if (d.Dangerous) AddTag("Caution", TagKind.Warning);
        if (d.Advanced) AddTag("Advanced", TagKind.Neutral);
        if (d.RequiresRestart) AddTag("Restart required", TagKind.Neutral);

        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title } };
        TextBlock? description = null;
        if (!string.IsNullOrEmpty(d.Description))
        {
            description = new TextBlock { Text = d.Description, Classes = { "caption", "prose" }, TextWrapping = TextWrapping.Wrap };
            left.Children.Add(description);
        }
        TextBlock? condition = null;
        if (_search && !string.IsNullOrEmpty(d.VisibleWhen))
        {
            condition = new TextBlock { Text = ConditionText(d.VisibleWhen, d.Category), Classes = { "caption", "prose" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
            left.Children.Add(condition);
        }
        var error = new TextBlock { Classes = { "prose" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        error.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(Tokens.Danger));
        left.Children.Add(error);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"), MinHeight = 40 };
        grid.Children.Add(left);
        var editor = BuildEditor(d, out bool wide);
        if (wide)
        {
            editor.Margin = new Thickness(0, 8, 0, 0);
            Grid.SetRow(editor, 1);
            Grid.SetColumnSpan(editor, 2);
            Grid.SetColumnSpan(left, 2);
        }
        else
        {
            editor.Margin = new Thickness(12, 0, 0, 0);
            editor.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(editor, 1);
        }
        grid.Children.Add(editor);
        AutomationProperties.SetName(grid, d.Label);

        // Clicking the label or the description of an on/off setting toggles it, as the label of a check box does.
        if (editor is CheckBox box)
        {
            void Toggle(object? s, PointerReleasedEventArgs e)
            {
                if (box.IsEffectivelyEnabled && e.InitialPressMouseButton == MouseButton.Left) box.IsChecked = box.IsChecked != true;
            }
            label.PointerReleased += Toggle;
            if (description is not null) description.PointerReleased += Toggle;
            label.Cursor = new Cursor(StandardCursorType.Hand);
        }

        var wrapper = new Border { Padding = new Thickness(0, 10), Child = grid };
        var divider = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top };
        divider.Bind(Border.BackgroundProperty, this.GetResourceObservable(Tokens.LineSoft));
        var root = new Grid { Children = { wrapper, divider } };
        var row = new Row(d, root, editor, error, condition) { Divider = divider, StateTag = stateTag };
        if (_rejected.TryGetValue(d.Key, out var rej)) ShowError(row, rej.Error);
        return row;
    }

    /// <summary>A condition in words: "Shown when Protection is Compatible".</summary>
    internal string ConditionText(string condition, string category)
    {
        bool negate = condition.StartsWith('!');
        string expr = negate ? condition[1..] : condition;
        string name = expr;
        string? value = null;
        int eq = expr.IndexOf('=');
        if (eq > 0) { name = expr[..eq]; value = expr[(eq + 1)..]; }
        var d = _all.FirstOrDefault(x => x.Category == category && x.Key.EndsWith("." + name, StringComparison.Ordinal))
                ?? _all.FirstOrDefault(x => x.Key.EndsWith("." + name, StringComparison.Ordinal));
        string what = d?.Label ?? Humanize.Words(name);
        if (value is null) return $"Shown when \"{what}\" is {(negate ? "off" : "on")}.";
        string shown = d?.ValueType.IsEnum == true ? Humanize.Words(value) : value;
        return $"Shown when \"{what}\" is {(negate ? "not " : "")}{shown}.";
    }

    private Control BuildEditor(SettingDescriptor d, out bool wide)
    {
        wide = false;
        object? value = _rejected.TryGetValue(d.Key, out var rejected) ? rejected.Value : d.Get();
        var t = d.ValueType;
        if (t == typeof(bool)) return BoolEditor(d, value is true);
        if (t.IsEnum || d.Choices is { Count: > 0 }) return ChoiceEditor(d, value?.ToString());
        if (SettingDescriptor.IsNumeric(t)) return NumberEditor(d, value);
        if (t == typeof(List<string>))
        {
            wide = true;
            var tb = new TextBox
            {
                AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 80, MaxHeight = 160,
                Text = value is string s ? s : string.Join(Environment.NewLine, value as List<string> ?? []),
            };
            NameEditor(tb, d);
            OnEdited(tb, t => Commit(d, t));
            return tb;
        }
        if (d.Editor == SettingEditor.Password) { wide = true; return SecretEditor(d, value?.ToString() ?? ""); }
        var text = new TextBox { Text = value?.ToString() ?? "" };
        NameEditor(text, d);
        OnEdited(text, t => Commit(d, t));
        if (d.Editor == SettingEditor.ByteSize)
        {
            text.Width = 140;
            var hint = new TextBlock { Text = "bytes, or with K, M or G (for example 64M)", Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            var p = new DockPanel { Children = { text, hint } };
            DockPanel.SetDock(text, Dock.Left);
            wide = true;
            return p;
        }
        if (d.Editor is SettingEditor.FolderPath or SettingEditor.FilePath)
        {
            wide = true;
            text.Classes.Add("user");
            var browse = new Button { Content = "Browse…", Margin = new Thickness(8, 0, 0, 0) };
            AutomationProperties.SetName(browse, "Browse for " + d.Label);
            browse.Click += async (_, _) =>
            {
                string? picked = d.Editor == SettingEditor.FolderPath
                    ? await Ui.PickFolderAsync(d.Label)
                    : (await Ui.PickFilesAsync(d.Label, [], multiple: false)).FirstOrDefault();
                if (picked is not null) text.Text = picked;
            };
            var p = new DockPanel { Children = { browse, text } };
            DockPanel.SetDock(browse, Dock.Right);
            return p;
        }
        wide = true;
        return text;
    }

    /// <summary>Calls <paramref name="edited"/> when the box's text really changes (a text box reports its first text
    /// too, after the fact). The returned action records text the code puts in the box, which is no edit.</summary>
    internal static Action<string> OnEdited(TextBox box, Action<string> edited)
    {
        string last = box.Text ?? "";
        box.TextChanged += (_, _) =>
        {
            string now = box.Text ?? "";
            if (now == last) return;
            last = now;
            edited(now);
        };
        return s => last = s;
    }

    private static void NameEditor(Control c, SettingDescriptor d)
    {
        AutomationProperties.SetName(c, d.Label);
        if (!string.IsNullOrEmpty(d.Description)) AutomationProperties.SetHelpText(c, d.Description);
    }

    /// <summary>An on/off setting: a check box without words (its row's label names it); dangerous settings ask first
    /// and put the box back without asking again when the answer is No.</summary>
    private CheckBox BoolEditor(SettingDescriptor d, bool on)
    {
        var cb = new CheckBox { IsChecked = on, MinWidth = 24, MinHeight = 24 };
        NameEditor(cb, d);
        bool restoring = false;
        cb.IsCheckedChanged += async (_, _) =>
        {
            if (restoring) return;
            bool wanted = cb.IsChecked == true;
            if (d.NeedsConfirmation(wanted) && !await Ui.ConfirmAsync(d.WarningText + "\n\nContinue?"))
            {
                restoring = true; // put the box back without asking again
                try { cb.IsChecked = !wanted; }
                finally { restoring = false; }
                return;
            }
            Commit(d, wanted);
        };
        return cb;
    }

    /// <summary>A choice: enum names shown as words and saved raw; other lists verbatim. A value that is not in the list
    /// is shown as itself, never as the first choice.</summary>
    private ComboBox ChoiceEditor(SettingDescriptor d, string? value)
    {
        var raw = (d.Choices ?? []).ToList();
        if (value is not null && !raw.Contains(value)) raw.Add(value);
        bool words = HumanizeEnums && d.ValueType.IsEnum;
        var items = raw.Select(r => new ComboBoxItem { Content = words ? Humanize.Choice(r).Display : r, Tag = r }).ToList();
        foreach (var i in items) AutomationProperties.SetName(i, (string)i.Content!);
        var combo = new ComboBox { ItemsSource = items, MinWidth = 200 };
        combo.SelectedItem = items.FirstOrDefault(i => (string)i.Tag! == value);
        NameEditor(combo, d);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem { Tag: string v } && v != value)
            {
                value = v;
                Commit(d, v);
            }
        };
        return combo;
    }

    /// <summary>A number in a text box (no rounding of a saved value), with its unit beside it.</summary>
    private Control NumberEditor(SettingDescriptor d, object? value)
    {
        var t = d.ValueType;
        string text = value switch
        {
            string s => s,
            null => "",
            _ when t == typeof(double) || t == typeof(float) => Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("0.###", CultureInfo.CurrentCulture),
            _ => Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(d.GroupDigits ? "N0" : "0", CultureInfo.CurrentCulture),
        };
        var box = new TextBox { Text = text, Width = 140, HorizontalContentAlignment = HorizontalAlignment.Right, Classes = { "num" } };
        NameEditor(box, d);
        OnEdited(box, typed =>
        {
            string s = typed.Trim();
            if (ParseNumber(s, t) is { } n) Commit(d, n);
            else SetError(d, s, t == typeof(int) || t == typeof(long) ? "Enter a whole number." : "Enter a number.");
        });
        if (d.Unit is null) return box;
        var unit = new TextBlock { Text = d.Unit.Trim(), Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { box, unit } };
    }

    /// <summary>Parses a number typed in the current culture (digit groups allowed) or in the invariant one.</summary>
    internal static object? ParseNumber(string s, Type t)
    {
        foreach (var culture in new[] { CultureInfo.CurrentCulture, CultureInfo.InvariantCulture })
        {
            if (t == typeof(int) && int.TryParse(s, NumberStyles.Integer | NumberStyles.AllowThousands, culture, out int i)) return i;
            if (t == typeof(long) && long.TryParse(s, NumberStyles.Integer | NumberStyles.AllowThousands, culture, out long l)) return l;
            if ((t == typeof(double) || t == typeof(float)) && double.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, culture, out double v) && double.IsFinite(v))
                return t == typeof(float) ? (float)v : v;
        }
        return null;
    }

    /// <summary>A password or key: the kit's masked box in Mono with a Show toggle. When the saved value was withheld,
    /// Show fetches it (<see cref="RevealSecret"/>) without counting as an edit.</summary>
    private Control SecretEditor(SettingDescriptor d, string value)
    {
        var box = new SecretBox { Text = value };
        box.Bind(TextBox.FontFamilyProperty, box.GetResourceObservable("FontMono"));
        NameEditor(box, d);
        if (value.Length == 0 && SecretIsSet?.Invoke(d) == true) box.PlaceholderText = "A value is saved. Show reveals it; typing replaces it.";
        var setByCode = OnEdited(box, t => Commit(d, t));
        var show = new ToggleButton(d.Label);
        show.Toggled += async on =>
        {
            if (on && string.IsNullOrEmpty(box.Text) && !_rejected.ContainsKey(d.Key) && RevealSecret is { } reveal && SecretIsSet?.Invoke(d) == true)
            {
                string? saved = await reveal(d);
                if (saved is not null && string.IsNullOrEmpty(box.Text))
                {
                    setByCode(saved); // shown, not edited
                    box.Text = saved;
                }
            }
            box.Reveal = on;
        };
        box.DetachedFromVisualTree += (_, _) => show.Reset();
        var p = new DockPanel { Children = { show.Button, box } };
        show.Button.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(show.Button, Dock.Right);
        return p;
    }

    /// <summary>A Show/Hide button for a secret.</summary>
    private sealed class ToggleButton
    {
        public Button Button { get; } = new() { Content = "Show", MinWidth = 72 };
        private bool _on;

        public ToggleButton(string what)
        {
            AutomationProperties.SetName(Button, "Show " + what);
            Button.Click += (_, _) => Set(!_on);
        }

        public event Action<bool>? Toggled;

        private void Set(bool on)
        {
            _on = on;
            Button.Content = on ? "Hide" : "Show";
            Toggled?.Invoke(on);
        }

        public void Reset()
        {
            if (_on) Set(false);
        }
    }

    // ------------------------------------------------------------------ values and errors

    /// <summary>Settings whose last input was rejected, as "label: reason". The rejected input was not applied.</summary>
    public IReadOnlyList<string> Errors => _rejected.Values.Select(r => $"{r.Label}: {r.Error}").ToList();

    /// <summary>The keys that hold rejected input.</summary>
    public IReadOnlyCollection<string> RejectedKeys => _rejected.Keys;

    /// <summary>Forgets rejected input: of one category, or of all settings when <paramref name="category"/> is null.</summary>
    public void ClearRejected(string? category = null)
    {
        bool any = false;
        foreach (var k in _rejected.Where(kv => category is null || kv.Value.Category == category).Select(kv => kv.Key).ToList())
            any |= _rejected.Remove(k);
        if (any) RejectedChanged?.Invoke();
    }

    /// <summary>Forgets the rejected input of one setting (its saved value changed elsewhere).</summary>
    public void DropRejected(string key)
    {
        if (_rejected.Remove(key)) RejectedChanged?.Invoke();
    }

    private void Commit(SettingDescriptor d, object? value)
    {
        string? err = d.Validate(value);
        if (err is null)
        {
            try { d.Set(value); }
            catch (Exception e) when (e is FormatException or InvalidCastException or ArgumentException or OverflowException) { err = e.Message; }
        }
        SetError(d, value, err);
        if (err is not null) return;
        UpdateStates();
        Changed?.Invoke(d);
    }

    /// <summary>Shows (or clears) the error line under a setting's editor and keeps the rejected input.</summary>
    private void SetError(SettingDescriptor d, object? value, string? message)
    {
        bool had = _rejected.ContainsKey(d.Key);
        if (message is null) _rejected.Remove(d.Key);
        else _rejected[d.Key] = new Rejected(d.Label, d.Category, value, message);
        if (_rows.FirstOrDefault(r => r.D.Key == d.Key) is { } row) ShowError(row, message);
        if (had != (message is not null)) RejectedChanged?.Invoke();
    }

    private static void ShowError(Row row, string? message)
    {
        row.Error.Text = message ?? "";
        row.Error.IsVisible = message is not null;
    }

    /// <summary>Shows, hides, enables and disables rows by their conditions and the experimental switch.</summary>
    public void UpdateStates()
    {
        bool exp = _experimentalEnabled();
        foreach (var r in _rows)
        {
            if (r.StateTag is { } tag)
            {
                bool on = r.D.Get() is true;
                tag.Text = on ? "Recommended" : "Caution";
                tag.Kind = on ? TagKind.Success : TagKind.Warning;
            }
            bool visible = SettingReflector.Evaluate(r.D.VisibleWhen, _all, r.D.Category);
            bool enabled = SettingReflector.Evaluate(r.D.EnabledWhen, _all, r.D.Category) && (!r.D.Experimental || exp);
            if (_search && !visible)
            {
                r.Root.IsVisible = true;
                r.Editor.IsEnabled = false;
                if (r.Condition is not null) r.Condition.IsVisible = true;
            }
            else
            {
                r.Root.IsVisible = visible;
                r.Editor.IsEnabled = enabled;
                if (r.Condition is not null) r.Condition.IsVisible = false;
            }
        }
        foreach (var (card, rows) in _cards)
        {
            bool first = true;
            foreach (var r in rows)
            {
                if (!r.Root.IsVisible) continue;
                if (r.Divider is not null) r.Divider.IsVisible = !first;
                first = false;
            }
            card.IsVisible = !first;
        }
    }
}
