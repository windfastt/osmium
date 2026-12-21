using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Desktop.Link;
using Osmium.Desktop.Theming;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Tests.Kit;

/// <summary>What the page work found in the kit: audit false positives, stock controls in high contrast and disabled,
/// scroll bars and logs, the banner's second action, list columns by width, and the window's operations.</summary>
[Collection(nameof(Shell.ShellTests))]
public class KitFixTests
{
    [Fact]
    public void TheWindowKeepsTheNewestLogEntriesUpToItsBound()
    {
        static LogEntry E(int n) => new(new DateTime(2026, 1, 1).AddSeconds(n), "info", "line " + n);
        var list = new List<LogEntry>();
        HostLink.AppendLog(list, Enumerable.Range(0, HostLink.LogKept - 10).Select(E).ToList());
        Assert.Equal(HostLink.LogKept - 10, list.Count);
        HostLink.AppendLog(list, Enumerable.Range(HostLink.LogKept - 10, 25).Select(E).ToList());
        Assert.Equal(HostLink.LogKept, list.Count);
        Assert.Equal("line 15", list[0].Message);
        Assert.Equal($"line {HostLink.LogKept + 14}", list[^1].Message);
        HostLink.AppendLog(list, Enumerable.Range(0, HostLink.LogKept + 3).Select(E).ToList());
        Assert.Equal(HostLink.LogKept, list.Count);
        Assert.Equal("line 3", list[0].Message);
    }

    private static Window Host(Control c, double w = 600, double h = 400, string theme = "light") => Render.Host(c, w, h, Render.Variant(theme));

    [Fact]
    public Task WrappedTextEndingInASpaceAndTrimmedListCellsAreNotCut() => Headless.Run(() =>
    {
        var hint = new TextBlock
        {
            Text = "Drop files or folders here, or add them with Add files. ", TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, Width = 213, HorizontalAlignment = HorizontalAlignment.Center,
        };
        var list = new OsmiumList
        {
            Columns = [new OsmiumListColumn<string>("Name", s => s, null, ColumnClass.Flex), new OsmiumListColumn<string>("Kind", s => s, null, ColumnClass.Text, 60)],
            ItemsSource = new[] { "a-very-long-file-name-that-does-not-fit-in-sixty-dips.txt" },
            Height = 200,
        };
        var combo = new ComboBox { ItemsSource = new[] { "Fast", "Balanced" }, SelectedIndex = 1, Width = 160 };
        Avalonia.Automation.AutomationProperties.SetName(combo, "Profile");
        var w = Host(new StackPanel { Spacing = 8, Children = { hint, list, combo } });
        Dispatcher.UIThread.RunJobs();
        var findings = LayoutAudit.Run(w);
        Assert.True(findings.Count == 0, string.Join("\n", findings));
        w.Close();
    });

    [Fact]
    public Task InHighContrastStockControlsUseTheSystemColoursAndDisabledTextIsTheDisabledColour() => Headless.Run(() =>
    {
        var check = new CheckBox { Content = "Remember", IsChecked = true };
        var combo = new ComboBox { ItemsSource = new[] { "A" }, SelectedIndex = 0, IsEnabled = false, Width = 120 };
        var w = Host(new StackPanel { Children = { check, combo } }, theme: "hc");
        bool Is(string key, Color expected) =>
            w.TryFindResource(key, w.ActualThemeVariant, out var v) && v is ISolidColorBrush b && b.Color == expected;
        Assert.True(Is("CheckBoxCheckBackgroundFillChecked", Tokens.HighContrastColorOf(ColorToken.Accent)));
        Assert.True(Is("ComboBoxDropDownGlyphForeground", Tokens.HighContrastColorOf(ColorToken.Text)));
        Assert.True(Is("ComboBoxForegroundDisabled", Tokens.HighContrastDisabledText()));
        Assert.True(Is("TextControlPlaceholderForeground", Tokens.HighContrastColorOf(ColorToken.Text)));
        w.Close();

        foreach (var theme in new[] { "light", "dark" })
        {
            var lw = Host(new ComboBox { ItemsSource = new[] { "A" }, SelectedIndex = 0, IsEnabled = false }, theme: theme);
            Assert.True(lw.TryFindResource("ComboBoxForegroundDisabled", lw.ActualThemeVariant, out var v));
            Assert.Equal(Tokens.ColorOf(ColorToken.Muted, theme == "dark"), ((ISolidColorBrush)v!).Color); // Muted on Card: a declared pair
            lw.Close();
        }
    });

    [Fact]
    public Task ALogWrapsLongLinesWithoutAHorizontalScrollBar() => Headless.Run(() =>
    {
        var log = new TextBox { Classes = { "log" }, Text = string.Join(" ", Enumerable.Repeat("a-long-log-line", 60)), Height = 200 };
        Avalonia.Automation.AutomationProperties.SetName(log, "Log");
        var w = Host(log);
        Assert.Equal(TextWrapping.Wrap, log.TextWrapping);
        Assert.True(log.IsReadOnly);
        Assert.Equal(ScrollBarVisibility.Disabled, ScrollViewer.GetHorizontalScrollBarVisibility(log));
        Assert.DoesNotContain(log.GetVisualDescendants().OfType<ScrollBar>(), s => s.Orientation == Orientation.Horizontal && s.IsEffectivelyVisible);
        w.Close();
    });

    [Fact]
    public Task ABannerOffersASecondAction() => Headless.Run(() =>
    {
        var banner = new Banner { Kind = BannerKind.Warning, Text = "Two files were left in place.", ActionText = "Show", SecondActionText = "Show…" };
        int first = 0, second = 0;
        banner.ActionClick += (_, _) => first++;
        banner.SecondActionClick += (_, _) => second++;
        var w = Host(banner, 700);
        var buttons = banner.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        Assert.Equal(2, buttons.Count);
        buttons.Single(b => (string?)b.Content == "Show…").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        buttons.Single(b => (string?)b.Content == "Show").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal((1, 1), (first, second));
        Assert.Empty(LayoutAudit.Run(w));
        banner.SecondActionText = null;
        Assert.Single(banner.GetVisualDescendants().OfType<Button>(), b => b.IsVisible);
        w.Close();
    });

    [Fact]
    public Task ListColumnsHideBelowTheirWidthAndTheFlexColumnKeepsItsMinimum() => Headless.Run(() =>
    {
        var list = new OsmiumList
        {
            Columns =
            [
                new OsmiumListColumn<string>("Name", s => s, null, ColumnClass.Flex) { MinWidth = 200 },
                new OsmiumListColumn<string>("Modified", s => "today", null, ColumnClass.Text, 140) { HideBelow = 700 },
                new OsmiumListColumn<string>("Size", s => "1 KB", null, ColumnClass.Number, 90),
            ],
            ItemsSource = new[] { "a.txt", "b.txt" },
        };
        var w = Host(list, 600);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([true, false, true], list.HeaderButtons.Select(b => b.IsVisible));
        Assert.Equal(200, list.Definitions()[0].MinWidth);
        var row = list.Inner.GetVisualDescendants().OfType<Grid>().First(g => g is IListRow);
        Assert.Equal(2, row.Children.Count);
        Assert.Equal(32, list.Inner.ContainerFromIndex(0)!.Bounds.Height); // 30 inside the row's 1-DIP border
        w.Width = 900;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([true, true, true], list.HeaderButtons.Select(b => b.IsVisible));
        Assert.Equal(3, list.Inner.GetVisualDescendants().OfType<Grid>().First(g => g is IListRow).Children.Count);
        Assert.Empty(LayoutAudit.Run(w));
        w.Close();
    });

    [Fact]
    public Task TheWindowsOperationsAreNamedAndHoldTheLinger() => Headless.Run(() =>
    {
        var host = HostLink.Offline();
        host.Linger = new LingerClock(LinkProtocol.Linger, () => DateTime.UtcNow.AddHours(1));
        var lab = host.BeginOperation("Lab run");
        Assert.Equal(["Lab run"], host.RunningOperations);
        Assert.True(host.Linger.Held);
        lab.Dispose();
        lab.Dispose();
        Assert.Empty(host.RunningOperations);
        Assert.False(host.Linger.Held);
    });
}
