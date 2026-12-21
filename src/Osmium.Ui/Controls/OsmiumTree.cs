using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>One node of an <see cref="OsmiumTree"/>: its text, its icon, the caller's value and its children.</summary>
public sealed class OsmiumTreeNode(string text, object? value = null, string? glyph = "Folder")
{
    public string Text { get; set; } = text;
    public object? Value { get; } = value;
    public string? Glyph { get; set; } = glyph;
    public List<OsmiumTreeNode> Children { get; } = [];
    public bool IsExpanded { get; internal set; }

    /// <summary>The node's parent (null for a root), its depth (0 for a root) and its place among its siblings.</summary>
    public OsmiumTreeNode? Parent { get; internal set; }
    public int Level { get; internal set; }
    public int PositionInSet { get; internal set; }
    public int SizeOfSet { get; internal set; }
}

/// <summary>
/// The kit's folder tree: a virtualised list of the visible nodes (Avalonia's TreeView creates a control for every
/// node, which a folder with 10,000 subfolders makes slow), each row indented by its level with an expander glyph.
/// For screen readers each row is a tree item with the ExpandCollapse pattern, named by its text and described with its
/// level and its place among its siblings. Keyboard: Up and Down move, Right expands or goes to the first child, Left
/// collapses or goes to the parent, Home and End go to the first and last row, Enter activates. The TreeView look: rows
/// as in <see cref="OsmiumList"/>. UI thread only.
/// </summary>
public sealed class OsmiumTree : UserControl
{
    private readonly TreeList _list;
    private readonly AvaloniaList<OsmiumTreeNode> _visible = [];
    private IReadOnlyList<OsmiumTreeNode> _roots = [];

    public OsmiumTree()
    {
        _list = new TreeList(this) { SelectionMode = SelectionMode.Single, Background = Brushes.Transparent, ItemsSource = _visible };
        _list.ItemTemplate = new FuncDataTemplate<OsmiumTreeNode>((_, _) => new TreeRow(this), supportsRecycling: true);
        _list.SelectionChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);
        _list.DoubleTapped += (_, _) => { if (SelectedNode is { } n) Activated?.Invoke(this, n); };
        _list.AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Content = _list;
        AutomationProperties.SetName(_list, "Folders");
    }

    /// <summary>The tree's name for screen readers.</summary>
    public string TreeName
    {
        get => AutomationProperties.GetName(_list) ?? "";
        set => AutomationProperties.SetName(_list, value);
    }

    internal ListBox Inner => _list;

    /// <summary>The top-level nodes. Setting them shows them collapsed (or as their IsExpanded says).</summary>
    public IReadOnlyList<OsmiumTreeNode> Roots
    {
        get => _roots;
        set
        {
            _roots = value;
            LinkAll(value);
            _visible.Clear();
            var rows = new List<OsmiumTreeNode>();
            foreach (var r in value) AddVisible(r, rows);
            _visible.AddRange(rows);
        }
    }

    /// <summary>The nodes shown now, top to bottom.</summary>
    public IReadOnlyList<OsmiumTreeNode> VisibleNodes => _visible;

    public OsmiumTreeNode? SelectedNode
    {
        get => _list.SelectedItem as OsmiumTreeNode;
        set
        {
            if (value is not null) RevealNode(value);
            _list.SelectedItem = value;
            if (value is not null) _list.ScrollIntoView(value);
        }
    }

    public event EventHandler? SelectionChanged;
    /// <summary>A node was activated (double-click or Enter).</summary>
    public event EventHandler<OsmiumTreeNode>? Activated;
    /// <summary>A node is about to expand: callers may fill its children here (a folder read on demand).</summary>
    public event EventHandler<OsmiumTreeNode>? Expanding;

    /// <summary>A node was expanded or collapsed (its row redraws its expander).</summary>
    internal event Action<OsmiumTreeNode>? Toggled;

    private static void Link(OsmiumTreeNode? parent, IReadOnlyList<OsmiumTreeNode> nodes, int level)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            n.Parent = parent;
            n.Level = level;
            n.PositionInSet = i + 1;
            n.SizeOfSet = nodes.Count;
        }
    }

    /// <summary>Sets every node's parent, level and place, down the whole tree (without recursion: chains can be deep).</summary>
    private static void LinkAll(IReadOnlyList<OsmiumTreeNode> roots)
    {
        Link(null, roots, 0);
        var pending = new Stack<OsmiumTreeNode>(roots);
        while (pending.TryPop(out var n))
        {
            Link(n, n.Children, n.Level + 1);
            foreach (var c in n.Children) pending.Push(c);
        }
    }

    private static void AddVisible(OsmiumTreeNode n, List<OsmiumTreeNode> into)
    {
        into.Add(n);
        if (!n.IsExpanded) return;
        Link(n, n.Children, n.Level + 1);
        foreach (var c in n.Children) AddVisible(c, into);
    }

    /// <summary>Shows <paramref name="node"/>'s children.</summary>
    public void Expand(OsmiumTreeNode node)
    {
        if (node.IsExpanded) return;
        Expanding?.Invoke(this, node);
        if (node.Children.Count == 0) return;
        node.IsExpanded = true;
        int at = _visible.IndexOf(node);
        if (at < 0) return;
        var rows = new List<OsmiumTreeNode>();
        Link(node, node.Children, node.Level + 1);
        foreach (var c in node.Children) AddVisible(c, rows);
        _visible.InsertRange(at + 1, rows);
        Toggled?.Invoke(node);
    }

    /// <summary>Hides <paramref name="node"/>'s descendants.</summary>
    public void Collapse(OsmiumTreeNode node)
    {
        if (!node.IsExpanded) return;
        node.IsExpanded = false;
        int at = _visible.IndexOf(node);
        if (at < 0) return;
        int end = at + 1;
        while (end < _visible.Count && _visible[end].Level > node.Level) end++;
        _visible.RemoveRange(at + 1, end - at - 1);
        Toggled?.Invoke(node);
    }

    /// <summary>Expands every ancestor of <paramref name="node"/> so that it shows.</summary>
    public void RevealNode(OsmiumTreeNode node)
    {
        var chain = new Stack<OsmiumTreeNode>();
        for (var p = node.Parent; p is not null; p = p.Parent) chain.Push(p);
        while (chain.TryPop(out var p)) Expand(p);
    }

    /// <summary>Toggles <paramref name="node"/>.</summary>
    public void Toggle(OsmiumTreeNode node)
    {
        if (node.IsExpanded) Collapse(node); else Expand(node);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (SelectedNode is not { } n)
        {
            if (e.Key is Key.Down or Key.Home && _visible.Count > 0) { SelectedNode = _visible[0]; e.Handled = true; }
            return;
        }
        switch (e.Key)
        {
            case Key.Right when n.Children.Count > 0 && !n.IsExpanded: Expand(n); break;
            case Key.Right when n.IsExpanded && n.Children.Count > 0: SelectedNode = n.Children[0]; break;
            case Key.Left when n.IsExpanded: Collapse(n); break;
            case Key.Left when n.Parent is not null: SelectedNode = n.Parent; break;
            case Key.Home: SelectedNode = _visible[0]; break;
            case Key.End: SelectedNode = _visible[^1]; break;
            case Key.Enter: Activated?.Invoke(this, n); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>The list that makes tree items for screen readers: a tree to UI Automation, with the list's Selection and
    /// Scroll patterns.</summary>
    private sealed class TreeList(OsmiumTree owner) : ListBox
    {
        protected override Type StyleKeyOverride => typeof(ListBox);

        protected override AutomationPeer OnCreateAutomationPeer() => new TreeListPeer(this);

        protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => new TreeItem(owner);

        protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
        {
            recycleKey = DefaultRecycleKey;
            return true;
        }

        protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
        {
            base.PrepareContainerForItemOverride(container, item, index);
            if (item is OsmiumTreeNode n)
            {
                AutomationProperties.SetName(container, n.Text);
                AutomationProperties.SetHelpText(container, $"level {n.Level + 1}, {n.PositionInSet} of {n.SizeOfSet}");
            }
        }
    }

    private sealed class TreeListPeer(ListBox owner) : ListBoxAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tree;
    }

    /// <summary>A row's container: a tree item with the ExpandCollapse pattern.</summary>
    internal sealed class TreeItem(OsmiumTree owner) : ListBoxItem
    {
        protected override Type StyleKeyOverride => typeof(ListBoxItem);
        protected override AutomationPeer OnCreateAutomationPeer() => new TreeItemPeer(this, owner);
    }

    internal sealed class TreeItemPeer(TreeItem item, OsmiumTree owner) : ListItemAutomationPeer(item), IExpandCollapseProvider
    {
        private OsmiumTreeNode? Node => item.DataContext as OsmiumTreeNode;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TreeItem;
        public ExpandCollapseState ExpandCollapseState => Node is not { } n || n.Children.Count == 0 ? ExpandCollapseState.LeafNode
            : n.IsExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
        public bool ShowsMenu => false;
        public void Expand() { if (Node is { } n) owner.Expand(n); }
        public void Collapse() { if (Node is { } n) owner.Collapse(n); }
    }

    /// <summary>One row: the indent, the expander, the icon and the text (UserText: folder names come from archives).</summary>
    private sealed class TreeRow : DockPanel
    {
        private readonly OsmiumTree _owner;
        private readonly Icon _expander = new() { Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _hit = new() { Width = 24, Height = 24, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center };
        private readonly Icon _glyph = new() { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 6, 0) };
        private readonly TextBlock _text = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Classes = { "user" } };

        public TreeRow(OsmiumTree owner)
        {
            _owner = owner;
            Height = 30;
            _hit.Child = _expander;
            _hit.PointerPressed += (_, e) =>
            {
                if (DataContext is OsmiumTreeNode n) { _owner.Toggle(n); e.Handled = true; }
            };
            _expander.Bind(Icon.ForegroundProperty, this.GetResourceObservable(Tokens.TextSecondary));
            _glyph.Bind(Icon.ForegroundProperty, this.GetResourceObservable(Tokens.TextSecondary));
            SetDock(_hit, Dock.Left);
            SetDock(_glyph, Dock.Left);
            Children.Add(_hit);
            Children.Add(_glyph);
            Children.Add(_text);
            owner.Toggled += node => { if (ReferenceEquals(node, DataContext)) Fill(); };
        }

        protected override void OnDataContextChanged(EventArgs e)
        {
            base.OnDataContextChanged(e);
            Fill();
        }

        private void Fill()
        {
            if (DataContext is not OsmiumTreeNode n) return;
            Margin = new Thickness(n.Level * 16, 0, 0, 0);
            _expander.Kind = n.IsExpanded ? "ChevronDown" : "ChevronRight";
            _expander.IsVisible = n.Children.Count > 0;
            _glyph.Kind = n.Glyph;
            _text.Text = n.Text;
        }
    }
}
