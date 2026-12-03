using System.Diagnostics;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Ui.Controls;

namespace Osmium.Ui.Tests.Kit;

/// <summary>The folder tree at scale: 10,000 sibling folders and a 1,000-deep chain stay virtual, keyboard navigation
/// reaches the end, and screen readers get tree items with the ExpandCollapse pattern. (Avalonia's own TreeView made a
/// control for each of the 10,000 folders, so the kit uses this flattened tree.)</summary>
public class TreeScaleTests(ITestOutputHelper output)
{
    private static int Realized(Control c)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        return c.GetVisualDescendants().OfType<ListBoxItem>().Count();
    }

    private static void Key(OsmiumTree tree, Key key) =>
        tree.Inner.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });

    [Fact]
    public Task TenThousandSiblingsStayVirtualAndTheKeyboardReachesTheEnd() => Headless.Run(() =>
    {
        var root = new OsmiumTreeNode("archive");
        for (int i = 0; i < 10_000; i++) root.Children.Add(new OsmiumTreeNode($"folder {i:D5}"));
        var tree = new OsmiumTree { Height = 600, Roots = [root] };
        var clock = Stopwatch.StartNew();
        var w = Render.Host(tree, 600, 700);
        tree.SelectedNode = root;
        Key(tree, Avalonia.Input.Key.Right);
        output.WriteLine($"expand 10,000 siblings: {clock.ElapsedMilliseconds} ms");
        Assert.Equal(10_001, tree.VisibleNodes.Count);
        Assert.InRange(Realized(tree), 1, 80);
        Key(tree, Avalonia.Input.Key.End);
        Assert.Equal("folder 09999", tree.SelectedNode!.Text);
        Assert.InRange(Realized(tree), 1, 80);
        var visible = tree.Inner.GetVisualDescendants().OfType<ListBoxItem>().ToList();
        Assert.Contains(visible, i => ControlAutomationPeer.CreatePeerForElement(i).GetName() == "folder 09999");
        Key(tree, Avalonia.Input.Key.Left);
        Assert.Same(root, tree.SelectedNode);
        Key(tree, Avalonia.Input.Key.Left);
        Assert.Single(tree.VisibleNodes);
        w.Close();
    });

    [Fact]
    public Task AThousandDeepChainExpandsToItsLeaf() => Headless.Run(() =>
    {
        var top = new OsmiumTreeNode("level 0");
        var node = top;
        for (int i = 1; i < 1000; i++)
        {
            var child = new OsmiumTreeNode($"level {i}");
            node.Children.Add(child);
            node = child;
        }
        var tree = new OsmiumTree { Height = 600, Roots = [top] };
        var w = Render.Host(tree, 600, 700);
        tree.SelectedNode = node;
        Assert.Equal(1000, tree.VisibleNodes.Count);
        Assert.Equal(999, node.Level);
        Assert.InRange(Realized(tree), 1, 80);
        var item = tree.Inner.GetVisualDescendants().OfType<ListBoxItem>().Single(i => ReferenceEquals(i.DataContext, node));
        var peer = ControlAutomationPeer.CreatePeerForElement(item);
        Assert.Equal(AutomationControlType.TreeItem, peer.GetAutomationControlType());
        Assert.Equal("level 999", peer.GetName());
        Assert.Equal("level 1000, 1 of 1", peer.GetHelpText());
        Assert.Equal(ExpandCollapseState.LeafNode, Assert.IsAssignableFrom<IExpandCollapseProvider>(peer).ExpandCollapseState);
        w.Close();
    });

    [Fact]
    public Task TheExpandCollapsePatternWorks() => Headless.Run(() =>
    {
        var root = new OsmiumTreeNode("docs") { Children = { new OsmiumTreeNode("a"), new OsmiumTreeNode("b") } };
        var tree = new OsmiumTree { Height = 300, Roots = [root] };
        var w = Render.Host(tree, 400, 400);
        Realized(tree);
        var item = tree.Inner.GetVisualDescendants().OfType<ListBoxItem>().Single();
        var expand = Assert.IsAssignableFrom<IExpandCollapseProvider>(ControlAutomationPeer.CreatePeerForElement(item));
        Assert.Equal(ExpandCollapseState.Collapsed, expand.ExpandCollapseState);
        expand.Expand();
        Assert.Equal(3, tree.VisibleNodes.Count);
        Assert.Equal(ExpandCollapseState.Expanded, expand.ExpandCollapseState);
        expand.Collapse();
        Assert.Single(tree.VisibleNodes);
        w.Close();
    });
}
