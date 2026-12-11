using System.Collections;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>How a column lays out: text (left, fixed width), the one flexible column that takes spare width, numbers
/// (right-aligned, tabular) or an icon.</summary>
public enum ColumnClass { Text, Flex, Number, Icon }

/// <summary>A column of an <see cref="OsmiumList"/>; create one with <see cref="OsmiumListColumn{T}"/>.</summary>
public abstract class OsmiumListColumn(string header, ColumnClass @class, double width)
{
    /// <summary>The header's text (also the header button's automation name).</summary>
    public string Header { get; } = header;
    public ColumnClass Class { get; } = @class;
    /// <summary>The width in DIPs; ignored for <see cref="ColumnClass.Flex"/>.</summary>
    public double Width { get; } = width;
    /// <summary>Whether the header sorts by this column.</summary>
    public abstract bool CanSort { get; }

    /// <summary>The column hides while the list is narrower than this (DIPs); 0 keeps it always.</summary>
    public double HideBelow { get; init; }

    /// <summary>For the flexible column: the narrowest it gets (DIPs); 0 for no minimum.</summary>
    public double MinWidth { get; init; }
    internal abstract string TextOf(object row);
    internal abstract int Compare(object a, object b);
    internal abstract Control? CellOf(object row);
}

/// <summary>
/// A typed column: the cell's text from <c>text</c> (also its automation name and the row's copied text), the header
/// sort from <c>compare</c> (none when null), an optional cell built in code, and the column class. Never a member-path
/// string or a binding created by name, so a native build keeps every column.
/// </summary>
public sealed class OsmiumListColumn<T>(string header, Func<T, string> text, Comparison<T>? compare = null,
    ColumnClass @class = ColumnClass.Text, double width = 120, Func<T, Control>? cell = null)
    : OsmiumListColumn(header, @class, width)
{
    public override bool CanSort => compare is not null;
    internal override string TextOf(object row) => row is T t ? text(t) : "";
    internal override int Compare(object a, object b) => compare is not null && a is T x && b is T y ? compare(x, y) : 0;
    internal override Control? CellOf(object row) => cell is not null && row is T t ? cell(t) : null;
}

/// <summary>
/// The kit's virtualised list (it stays fast at 100,000 rows: only the rows on screen have controls, and they are
/// reused while scrolling): 32-DIP rows (30 inside the row's 1-DIP border, which carries the focus outline), no grid lines,
/// columns that hide below a width the page gives (<see cref="OsmiumListColumn.HideBelow"/>) and a minimum width for
/// the flexible one, header text in TextSecondary with a sort indicator (a header is
/// a button: click, Enter or Space sorts by it, and its automation peer has the Invoke pattern), numbers right-aligned,
/// one flexible column taking the spare width, selection in Accent at about an eighth over Card with the text colour
/// unchanged, hover Subtle. Ctrl+A selects all and Ctrl+C copies the selected rows' text (<see cref="RowText"/>, by
/// default each column's text, tab-separated). <see cref="EmptyState"/> shows while there are no rows;
/// <see cref="DropHighlight"/> marks it as a drop target. For screen readers the list offers the Selection and Scroll
/// patterns, each row SelectionItem with its cells' text as its name. UI thread only.
/// </summary>
public sealed class OsmiumList : UserControl
{
    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty = AvaloniaProperty.Register<OsmiumList, IEnumerable?>(nameof(ItemsSource));
    public static readonly StyledProperty<bool> DropHighlightProperty = AvaloniaProperty.Register<OsmiumList, bool>(nameof(DropHighlight));

    private readonly Grid _header = new() { Height = 30 };
    private readonly ListBox _list = new() { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent };
    private readonly Panel _overlay = new();
    private IReadOnlyList<OsmiumListColumn> _columns = [];
    private List<object> _rows = [];
    private EmptyState? _empty;

    public OsmiumList()
    {
        _list.ItemTemplate = new FuncDataTemplate<object>((_, _) => new OsmiumListRow(this), supportsRecycling: true);
        _list.SelectionChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);
        _list.DoubleTapped += (_, _) => { if (SelectedItem is { } row) RowActivated?.Invoke(this, row); };
        // Each row's name for screen readers is its cells' text.
        _list.ContainerPrepared += (_, e) =>
        {
            if (e.Index >= 0 && e.Index < _rows.Count) AutomationProperties.SetName(e.Container, RowName(_rows[e.Index]));
        };
        var root = new DockPanel();
        DockPanel.SetDock(_header, Dock.Top);
        root.Children.Add(_header);
        root.Children.Add(new Panel { Children = { _list, _overlay } });
        Content = root;
        AutomationProperties.SetName(_list, "List");
    }

    /// <summary>The list's name for screen readers ("Files in the archive").</summary>
    public string ListName
    {
        get => AutomationProperties.GetName(_list) ?? "";
        set => AutomationProperties.SetName(_list, value);
    }

    /// <summary>The inner list box (tests and the shell's drop routing).</summary>
    internal ListBox Inner => _list;

    /// <summary>The header buttons, left to right.</summary>
    internal IReadOnlyList<Button> HeaderButtons => _header.Children.OfType<Button>().ToList();

    /// <summary>The columns, left to right. Setting them rebuilds the header and the rows.</summary>
    public IReadOnlyList<OsmiumListColumn> Columns
    {
        get => _columns;
        set { _columns = value; _layoutVersion++; _shownKey = ""; BuildHeader(); Refresh(); }
    }

    /// <summary>The rows; a collection that raises change notifications is followed.</summary>
    public IEnumerable? ItemsSource { get => GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }

    public SelectionMode SelectionMode { get => _list.SelectionMode; set => _list.SelectionMode = value; }
    public object? SelectedItem { get => _list.SelectedItem; set => _list.SelectedItem = value; }
    public IReadOnlyList<object> SelectedItems => _list.SelectedItems?.Cast<object>().ToList() ?? [];

    /// <summary>The text Ctrl+C copies for a row, one string per field; null: every column's text.</summary>
    public Func<object, string[]>? RowText { get; set; }

    /// <summary>The column the rows are sorted by, and the direction.</summary>
    public OsmiumListColumn? SortColumn { get; private set; }
    public bool SortDescending { get; private set; }

    /// <summary>Shown over the rows while there are none.</summary>
    public EmptyState? EmptyState
    {
        get => _empty;
        set
        {
            if (_empty is not null) _overlay.Children.Remove(_empty);
            _empty = value;
            if (value is not null) _overlay.Children.Add(value);
            UpdateEmpty();
        }
    }

    /// <summary>Files are dragged over the list: the empty state's highlight.</summary>
    public bool DropHighlight { get => GetValue(DropHighlightProperty); set => SetValue(DropHighlightProperty, value); }

    public event EventHandler? SelectionChanged;
    /// <summary>A row was activated (double-click or Enter).</summary>
    public event EventHandler<object>? RowActivated;
    /// <summary>The rows were sorted through a header.</summary>
    public event EventHandler? Sorted;

    /// <summary>Sorts by <paramref name="column"/>; without a direction, the same column again reverses it. Stable: rows
    /// that compare equal keep their order. The selection is kept.</summary>
    public void SortBy(OsmiumListColumn column, bool? descending = null)
    {
        if (!column.CanSort) return;
        SortDescending = descending ?? (SortColumn == column && !SortDescending);
        SortColumn = column;
        var selected = SelectedItems;
        BuildHeader();
        Refresh(fromDisplayOrder: true);
        foreach (var s in selected) _list.SelectedItems?.Add(s);
        Sorted?.Invoke(this, EventArgs.Empty);
    }

    public void SelectAll() => _list.SelectAll();

    /// <summary>The selected rows' text as Ctrl+C copies it: fields tab-separated, rows on lines, in display order.</summary>
    public string CopyText()
    {
        var selected = new HashSet<object>(_list.SelectedItems?.Cast<object>() ?? [], ReferenceEqualityComparer.Instance);
        return string.Join(Environment.NewLine, _rows.Where(selected.Contains)
            .Select(r => string.Join('\t', RowText?.Invoke(r) ?? _columns.Select(c => c.TextOf(r)).ToArray())));
    }

    /// <summary>The rows in display order.</summary>
    public IReadOnlyList<object> Rows => _rows;

    /// <summary>A row's name for screen readers: its cells' text, comma-separated.</summary>
    internal string RowName(object row) => string.Join(", ", _columns.Select(c => c.TextOf(row)).Where(t => t.Length > 0));

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty)
        {
            if (change.OldValue is INotifyCollectionChanged o) o.CollectionChanged -= OnSourceChanged;
            if (change.NewValue is INotifyCollectionChanged n) n.CollectionChanged += OnSourceChanged;
            Refresh();
        }
        else if (change.Property == DropHighlightProperty && _empty is not null) _empty.Highlight = DropHighlight;
    }

    private void OnSourceChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.A) { SelectAll(); e.Handled = true; }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.C && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            e.Handled = true;
            await clipboard.SetTextAsync(CopyText());
        }
        else if (e.Key == Key.Enter && SelectedItem is { } row) { RowActivated?.Invoke(this, row); e.Handled = true; }
    }

    /// <summary>Rebuilds the rows from the source, sorted by the sort column. A header sort starts from the order shown
    /// (<paramref name="fromDisplayOrder"/>), so sorting by one column and then another keeps the first order within
    /// equal values.</summary>
    private void Refresh(bool fromDisplayOrder = false)
    {
        var rows = fromDisplayOrder ? _rows.ToList() : ItemsSource?.Cast<object>().ToList() ?? [];
        if (SortColumn is { } c)
        {
            var keyed = new (object Row, int Index)[rows.Count];
            for (int i = 0; i < rows.Count; i++) keyed[i] = (rows[i], i);
            Array.Sort(keyed, (a, b) =>
            {
                int d = c.Compare(a.Row, b.Row);
                return d != 0 ? (SortDescending ? -d : d) : a.Index.CompareTo(b.Index);
            });
            rows = keyed.Select(x => x.Row).ToList();
        }
        _rows = rows;
        _list.ItemsSource = _rows;
        UpdateEmpty();
    }

    private void UpdateEmpty()
    {
        if (_empty is not null) _empty.IsVisible = _rows.Count == 0;
    }

    internal ColumnDefinitions Definitions()
    {
        var d = new ColumnDefinitions();
        foreach (var c in _columns)
            d.Add(!Shown(c) ? new ColumnDefinition(0, GridUnitType.Pixel)
                : c.Class == ColumnClass.Flex ? new ColumnDefinition(1, GridUnitType.Star) { MinWidth = c.MinWidth }
                : new ColumnDefinition(c.Width, GridUnitType.Pixel));
        return d;
    }

    /// <summary>Whether a column shows at the list's current width.</summary>
    internal bool Shown(OsmiumListColumn c) => c.HideBelow <= 0 || Bounds.Width <= 0 || Bounds.Width >= c.HideBelow;

    /// <summary>Changes each time the set of shown columns changes; rows rebuild their cells when theirs is older.</summary>
    private int _layoutVersion;
    private string _shownKey = "";
    private readonly HashSet<OsmiumListRow> _rowControls = [];

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        string key = string.Concat(_columns.Select(c => Shown(c) ? '1' : '0'));
        if (key == _shownKey) return;
        _shownKey = key;
        _layoutVersion++;
        BuildHeader();
        foreach (var row in _rowControls) row.Refill();
    }

    private void BuildHeader()
    {
        _header.Children.Clear();
        _header.ColumnDefinitions = Definitions();
        for (int i = 0; i < _columns.Count; i++)
        {
            var column = _columns[i];
            bool sorted = SortColumn == column;
            var words = new TextBlock { Text = column.Header, Classes = { "strong" }, VerticalAlignment = VerticalAlignment.Center };
            words.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(Tokens.TextSecondary));
            var arrow = new Icon { Kind = SortDescending ? "ChevronDown" : "Up", Width = 12, Height = 12, IsVisible = sorted, Margin = new Thickness(4, 0, 0, 0) };
            arrow.Bind(Icon.ForegroundProperty, this.GetResourceObservable(Tokens.TextSecondary));
            var b = new Button
            {
                Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { words, arrow } },
                Classes = { "flat" }, Padding = new Thickness(8, 0), MinHeight = 28, CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = column.Class == ColumnClass.Number ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                IsEnabled = column.CanSort,
            };
            AutomationProperties.SetName(b, column.Header);
            AutomationProperties.SetHelpText(b, sorted ? (SortDescending ? "sorted, descending" : "sorted, ascending") : column.CanSort ? "sorts by this column" : "");
            b.Click += (_, _) => SortBy(column);
            b.IsVisible = Shown(column);
            Grid.SetColumn(b, i);
            _header.Children.Add(b);
        }
    }

    /// <summary>One row's control, reused for whichever row scrolls into view.</summary>
    private sealed class OsmiumListRow : Grid, IListRow
    {
        private readonly OsmiumList _owner;
        private int _builtVersion = -1;

        public OsmiumListRow(OsmiumList owner)
        {
            _owner = owner;
            Height = 30;
            owner._rowControls.Add(this);
        }

        /// <summary>The shown columns changed: the cells are built again.</summary>
        internal void Refill() => Fill();

        protected override void OnDataContextChanged(EventArgs e)
        {
            base.OnDataContextChanged(e);
            Fill();
        }

        private void Fill()
        {
            Children.Clear();
            if (DataContext is not { } row) return;
            if (_builtVersion != _owner._layoutVersion || ColumnDefinitions.Count != _owner._columns.Count)
            {
                ColumnDefinitions = _owner.Definitions();
                _builtVersion = _owner._layoutVersion;
            }
            var columns = _owner._columns;
            for (int i = 0; i < columns.Count; i++)
            {
                var column = columns[i];
                if (!_owner.Shown(column)) continue;
                string text = column.TextOf(row);
                Control cell = column.CellOf(row) ?? new TextBlock
                {
                    Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                    TextAlignment = column.Class == ColumnClass.Number ? TextAlignment.Right : TextAlignment.Left,
                    Margin = new Thickness(8, 0), Classes = { "user", column.Class == ColumnClass.Number ? "num" : "text" },
                };
                AutomationProperties.SetName(cell, text);
                SetColumn(cell, i);
                Children.Add(cell);
            }
            AutomationProperties.SetName(this, _owner.RowName(row));
        }
    }
}
