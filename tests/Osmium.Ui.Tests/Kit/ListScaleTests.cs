using System.Diagnostics;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Ui.Controls;

namespace Osmium.Ui.Tests.Kit;

/// <summary>The list at 100,000 rows: only the visible rows have controls, sorting and selection work through the
/// header, its automation peer and the keyboard, and screen readers get the list and row patterns. Times are logged,
/// never asserted.</summary>
public class ListScaleTests(ITestOutputHelper output)
{
    private sealed record Entry(string Name, long Size, int Kind);

    private static List<Entry> Entries(int n)
    {
        var list = new List<Entry>(n);
        for (int i = 0; i < n; i++) list.Add(new Entry($"file-{(i * 7919) % n:D6}.bin", (i * 104729L) % 1_000_003, i % 5));
        return list;
    }

    private static OsmiumList List(List<Entry> rows) => new()
    {
        Height = 600,
        Columns =
        [
            new OsmiumListColumn<Entry>("Name", e => e.Name, (a, b) => string.CompareOrdinal(a.Name, b.Name), ColumnClass.Flex),
            new OsmiumListColumn<Entry>("Kind", e => e.Kind.ToString(System.Globalization.CultureInfo.InvariantCulture), (a, b) => a.Kind.CompareTo(b.Kind), ColumnClass.Text, 80),
            new OsmiumListColumn<Entry>("Size", e => e.Size.ToString("N0", System.Globalization.CultureInfo.InvariantCulture), (a, b) => a.Size.CompareTo(b.Size), ColumnClass.Number, 120),
        ],
        ItemsSource = rows,
    };

    private static int Realized(Control c)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        return c.GetVisualDescendants().OfType<ListBoxItem>().Count();
    }

    [Fact]
    public Task A100000RowListStaysVirtualAndSortsThroughItsHeaders() => Headless.Run(() =>
    {
        var clock = Stopwatch.StartNew();
        var rows = Entries(100_000);
        var list = List(rows);
        var w = Render.Host(list, 1000, 700);
        output.WriteLine($"build and first render: {clock.ElapsedMilliseconds} ms");
        Assert.InRange(Realized(list), 1, 80);

        clock.Restart();
        list.Inner.ScrollIntoView(list.Rows.Count - 1);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        output.WriteLine($"scroll to the end: {clock.ElapsedMilliseconds} ms");
        Assert.InRange(Realized(list), 1, 80);
        Assert.Contains(list.GetVisualDescendants().OfType<ListBoxItem>(), i => ReferenceEquals(i.DataContext, list.Rows[^1]));

        // Sort by size through the header button (as a click), then by kind through the header's automation peer.
        clock.Restart();
        list.HeaderButtons[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        output.WriteLine($"sort by size (click): {clock.ElapsedMilliseconds} ms");
        Assert.Equal(rows.Min(r => r.Size), ((Entry)list.Rows[0]).Size);
        var peer = ControlAutomationPeer.CreatePeerForElement(list.HeaderButtons[1]);
        clock.Restart();
        Assert.IsAssignableFrom<IInvokeProvider>(peer).Invoke();
        output.WriteLine($"sort by kind (Invoke): {clock.ElapsedMilliseconds} ms");
        Assert.Equal(0, ((Entry)list.Rows[0]).Kind);
        Assert.Equal(4, ((Entry)list.Rows[^1]).Kind);
        // Stable: within a kind the size order of the previous sort holds.
        var kind0 = list.Rows.Cast<Entry>().TakeWhile(e => e.Kind == 0).Select(e => e.Size).ToList();
        Assert.Equal(kind0.Order(), kind0);
        Assert.InRange(Realized(list), 1, 80);

        clock.Restart();
        list.SelectAll();
        string copied = list.CopyText();
        output.WriteLine($"select all and copy: {clock.ElapsedMilliseconds} ms");
        Assert.Equal(100_000, list.SelectedItems.Count);
        Assert.Equal(100_000, copied.Split(Environment.NewLine).Length);
        w.Close();
    });

    [Fact]
    public Task ScreenReadersGetTheListAndRowPatterns() => Headless.Run(() =>
    {
        var list = List(Entries(1000));
        list.ListName = "Files";
        var w = Render.Host(list, 800, 600);
        var listPeer = ControlAutomationPeer.CreatePeerForElement(list.Inner);
        Assert.Equal("Files", listPeer.GetName());
        Assert.NotNull(listPeer.GetProvider<ISelectionProvider>());
        var scroll = list.Inner.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.NotNull(ControlAutomationPeer.CreatePeerForElement(scroll).GetProvider<IScrollProvider>());
        var item = list.Inner.GetVisualDescendants().OfType<ListBoxItem>().First();
        var rowPeer = ControlAutomationPeer.CreatePeerForElement(item);
        Assert.NotNull(rowPeer.GetProvider<ISelectionItemProvider>());
        Assert.Equal(list.RowName(item.DataContext!), rowPeer.GetName());
        Assert.All(list.HeaderButtons, b => Assert.NotNull(ControlAutomationPeer.CreatePeerForElement(b).GetProvider<IInvokeProvider>()));
        w.Close();
    });
}
