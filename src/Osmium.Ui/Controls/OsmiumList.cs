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
/// The kit's virtualised list (it stays fast at 100,000 rows): 30-DIP rows, no grid lines, header text in
/// TextSecondary with a sort indicator (a header is a button: click, Enter or Space sorts by it), numbers right-aligned,
/// one flexible column taking the spare width, selection in Accent at about an eighth over Card with the text colour
/// unchanged, hover Subtle. Ctrl+A selects all and Ctrl+C copies the selected rows' text (<see cref="RowText"/>, by
/// default each column's text, tab-separated). <see cref="EmptyState"/> shows while there are no rows;
/// <see cref="DropHighlight"/> marks it as a drop target. Its automation peer offers the Grid, Selection and Scroll
/// patterns, each row SelectionItem. UI thread only.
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
        _list.ItemTemplate = new FuncDataTemplate<object>((row, _) => BuildRow(row), supportsRecycling: false);
        _list.SelectionChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);
        _list.DoubleTapped += (_, _) => { if (SelectedItem is { } row) RowActivated?.Invoke(this, row); };
        var root = new DockPanel();
        DockPanel.SetDock(_header, Dock.Top);
        root.Children.Add(_header);
        root.Children.Add(new Panel { Children = { _list, _overlay } });
        Content = root;
        AutomationProperties.SetName(_list, "List");
    }

    /// <summary>The columns, left to right. Setting them rebuilds the header and the rows.</summary>
    public IReadOnlyList<OsmiumListColumn> Columns
    {
        get => _columns;
        set { _columns = value; BuildHeader(); Refresh(); }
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

    /// <summary>Files are dragged over the list: the empty state's highlight (or a highlight border with rows).</summary>
    public bool DropHighlight { get => GetValue(DropHighlightProperty); set => SetValue(DropHighlightProperty, value); }

    public event EventHandler? SelectionChanged;
    /// <summary>A row was activated (double-click or Enter).</summary>
    public event EventHandler<object>? RowActivated;
    /// <summary>The rows were sorted through a header.</summary>
    public event EventHandler? Sorted;

    /// <summary>Sorts by <paramref name="column"/>; without a direction, the same column again reverses it.</summary>
    public void SortBy(OsmiumListColumn column, bool? descending = null)
    {
        if (!column.CanSort) return;
        SortDescending = descending ?? (SortColumn == column && !SortDescending);
        SortColumn = column;
        BuildHeader();
        Refresh();
        Sorted?.Invoke(this, EventArgs.Empty);
    }

    public void SelectAll() => _list.SelectAll();

    /// <summary>The selected rows' text as Ctrl+C copies it: fields tab-separated, rows on lines.</summary>
    public string CopyText() =>
        string.Join(Environment.NewLine, _rows.Where(r => _list.SelectedItems?.Contains(r) == true)
            .Select(r => string.Join('\t', RowText?.Invoke(r) ?? _columns.Select(c => c.TextOf(r)).ToArray())));

    /// <summary>The rows in display order.</summary>
    public IReadOnlyList<object> Rows => _rows;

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
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.A) { SelectAll(); e.Handled = true; }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.C && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            e.Handled = true;
            await clipboard.SetTextAsync(CopyText());
        }
        else if (e.Key == Key.Enter && SelectedItem is { } row) { RowActivated?.Invoke(this, row); e.Handled = true; }
    }

    private void Refresh()
    {
        var rows = ItemsSource?.Cast<object>().ToList() ?? [];
        if (SortColumn is { } c)
        {
            var sorted = rows.Select((r, i) => (r, i)).ToList();
            sorted.Sort((a, b) =>
            {
                int d = c.Compare(a.r, b.r);
                return d != 0 ? (SortDescending ? -d : d) : a.i.CompareTo(b.i);
            });
            rows = sorted.Select(x => x.r).ToList();
        }
        _rows = rows;
        _list.ItemsSource = _rows;
        UpdateEmpty();
    }

    private void UpdateEmpty()
    {
        if (_empty is not null) _empty.IsVisible = _rows.Count == 0;
    }

    private ColumnDefinitions Definitions() =>
        new(string.Join(',', _columns.Select(c => c.Class == ColumnClass.Flex ? "*" : c.Width.ToString(System.Globalization.CultureInfo.InvariantCulture))));

    private void BuildHeader()
    {
        _header.Children.Clear();
        _header.ColumnDefinitions = Definitions();
        for (int i = 0; i < _columns.Count; i++)
        {
            var column = _columns[i];
            string arrow = SortColumn == column ? (SortDescending ? " ↓" : " ↑") : "";
            var b = new Button
            {
                Content = column.Header + arrow, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = column.Class == ColumnClass.Number ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                IsEnabled = column.CanSort, MinHeight = 24,
            };
            AutomationProperties.SetName(b, column.Header);
            b.Click += (_, _) => SortBy(column);
            Grid.SetColumn(b, i);
            _header.Children.Add(b);
        }
    }

    private Control BuildRow(object row)
    {
        var grid = new Grid { ColumnDefinitions = Definitions(), Height = 30 };
        for (int i = 0; i < _columns.Count; i++)
        {
            var column = _columns[i];
            Control cell = column.CellOf(row) ?? new TextBlock
            {
                Text = column.TextOf(row), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = column.Class == ColumnClass.Number ? TextAlignment.Right : TextAlignment.Left,
                Margin = new Thickness(8, 0), Classes = { "user" },
            };
            AutomationProperties.SetName(cell, column.TextOf(row));
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        AutomationProperties.SetName(grid, string.Join(", ", _columns.Select(c => c.TextOf(row)).Where(t => t.Length > 0)));
        return grid;
    }
}
