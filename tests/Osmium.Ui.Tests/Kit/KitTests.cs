using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Desktop.Theming;
using Osmium.Ui.Controls;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Tests.Kit;

internal static class KitHost
{
    public static Window Show(Control c, double width = 600, double height = 400, ThemeVariant? theme = null)
    {
        var w = Render.Host(new StackPanel { Margin = new Thickness(16), Children = { c } }, width, height, theme);
        return w;
    }

    public static int Rgb(Color c) => (c.R << 16) | (c.G << 8) | c.B;
}

public class PageHeaderTests
{
    [Fact]
    public Task TheSpecLineHidesWhenEmptyAndTheTitleNamesIt() => Headless.Run(() =>
    {
        var h = new PageHeader { Title = "Compress", Lede = "Drop files here." };
        var w = KitHost.Show(h);
        Assert.Equal("Compress", AutomationProperties.GetName(h));
        Assert.Equal("Drop files here.", AutomationProperties.GetHelpText(h));
        var texts = h.GetVisualDescendants().OfType<TextBlock>().ToList();
        Assert.False(texts.Single(t => t.Classes.Contains("spec")).IsVisible);
        h.Spec = "12 files";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("12 FILES", texts.Single(t => t.Classes.Contains("spec")).Text);
        w.Close();
    });
}

public class CardTests
{
    [Fact]
    public Task TheHeadingRowShowsOnlyWithAHeading() => Headless.Run(() =>
    {
        var card = new Card { Content = new TextBlock { Text = "Body" } };
        var w = KitHost.Show(card);
        Assert.DoesNotContain(card.GetVisualDescendants().OfType<TextBlock>(), t => t.Classes.Contains("heading") && t.IsEffectivelyVisible);
        card.Header = "Summary";
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(card.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Summary" && t.IsEffectivelyVisible);
        var border = card.GetVisualDescendants().OfType<Border>().First();
        Assert.Equal(new CornerRadius(10), border.CornerRadius);
        Assert.True(border.ClipToBounds);
        w.Close();
    });
}

public class ButtonTests
{
    [Fact]
    public Task ButtonsHaveTheirFacesStatesAndMarks() => Headless.Run(() =>
    {
        var ghost = new Button { Content = "Cancel" };
        var primary = new Button { Content = "OK", Classes = { "primary" }, IsDefault = true };
        var w = KitHost.Show(new StackPanel { Spacing = 8, Children = { ghost, primary } });
        Assert.True(ghost.Bounds.Height >= 32 && ghost.Bounds.Width >= 24);
        Assert.Equal(Tokens.ColorOf(ColorToken.Card, false), ((ISolidColorBrush)ghost.Background!).Color);
        Assert.Equal(Tokens.ColorOf(ColorToken.Accent, false), ((ISolidColorBrush)primary.Background!).Color);
        Border Part(Button b, string name) => b.GetVisualDescendants().OfType<Border>().Single(x => x.Name == name);
        Assert.True(Part(primary, "defaultMark").IsVisible);
        Assert.False(Part(ghost, "defaultMark").IsVisible);
        Assert.False(Part(ghost, "ring").IsVisible);
        ghost.Focus(NavigationMethod.Tab);
        Dispatcher.UIThread.RunJobs();
        Assert.True(Part(ghost, "ring").IsVisible);
        Assert.True(Part(ghost, "ring").Margin.Left < 0, "the ring lies outside the face");
        w.Close();
    });
}

public class SegmentedChoiceTests
{
    [Fact]
    public Task ArrowsMoveTheSelectionAndOnlyOneSegmentIsATabStop() => Headless.Run(() =>
    {
        var seg = new SegmentedChoice { Items = ["Fast", "Balanced", "Max"], SelectedIndex = 1 };
        var w = KitHost.Show(seg);
        Assert.Single(seg.Segments, s => KeyboardNavigation.GetIsTabStop(s));
        Assert.All(seg.Segments, s => Assert.Equal(AutomationControlType.RadioButton, ControlAutomationPeer.CreatePeerForElement(s).GetAutomationControlType()));
        seg.Segments[1].Focus(NavigationMethod.Tab);
        seg.Segments[1].RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
        Assert.Equal("Max", seg.SelectedItem);
        seg.Segments[2].RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
        Assert.Equal("Fast", seg.SelectedItem);
        Assert.True(KeyboardNavigation.GetIsTabStop(seg.Segments[0]));
        Assert.Equal(true, seg.Segments[0].IsChecked);
        w.Close();
    });
}

public class TagAndBannerTests
{
    [Fact]
    public Task ATagShowsCapitalsAndIsNamedByItsWord() => Headless.Run(() =>
    {
        var tag = new Tag { Text = "Verified", Kind = TagKind.Success };
        var w = KitHost.Show(tag);
        Assert.Equal("VERIFIED", tag.GetVisualDescendants().OfType<TextBlock>().Single().Text);
        Assert.Equal("Verified", AutomationProperties.GetName(tag));
        w.Close();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BannerTextIsReadableOnEveryTint(bool dark)
    {
        foreach (var kind in Enum.GetValues<BannerKind>())
        {
            var tint = Banner.Tint(kind, dark ? ThemeVariant.Dark : ThemeVariant.Light);
            double text = Contrast.Ratio(ColorTokens.Get(ColorToken.Text, dark), KitHost.Rgb(tint));
            double mark = Contrast.Ratio(ColorTokens.Get(Banner.TokenOf(kind), dark), KitHost.Rgb(tint));
            Assert.True(text >= ColorTokens.Text, $"{kind}: Text on its tint {text:F2}");
            Assert.True(mark >= ColorTokens.NonText, $"{kind}: its glyph on its tint {mark:F2}");
        }
    }

    [Fact]
    public Task ALiveBannerIsAnnouncedAndItsActionWorks() => Headless.Run(() =>
    {
        int clicks = 0;
        var banner = new Banner { Kind = BannerKind.Error, Text = "Osmium stopped running.", ActionText = "Start Osmium", Live = true };
        banner.ActionClick += (_, _) => clicks++;
        var w = KitHost.Show(banner);
        Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(banner));
        banner.GetVisualDescendants().OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, clicks);
        w.Close();
    });
}

public class MeterTests
{
    [Fact]
    public Task AMeterIsAReadOnlyRangeThatSaysItsState() => Headless.Run(() =>
    {
        var m = new Meter { Value = 0.29, State = MeterState.Paused, Width = 200 };
        var w = KitHost.Show(m);
        var peer = ControlAutomationPeer.CreatePeerForElement(m);
        Assert.Equal(AutomationControlType.ProgressBar, peer.GetAutomationControlType());
        Assert.Equal("paused at 29 %", peer.GetName());
        var range = Assert.IsAssignableFrom<IRangeValueProvider>(peer);
        Assert.Equal(29, range.Value);
        Assert.True(range.IsReadOnly);
        Assert.Equal(Tokens.Warning, m.FillToken);
        m.State = MeterState.Failed;
        Assert.Equal(Tokens.Danger, m.FillToken);
        w.Close();
    });

    [Fact]
    public Task TheIndeterminateSegmentMovesOnlyWhileVisible() => Headless.Run(() =>
    {
        ThemeFollower.MotionOverride = true;
        try
        {
            var m = new Meter { Value = null, Width = 200 };
            var w = KitHost.Show(m);
            Assert.True(m.Animating);
            Assert.Equal("working", ControlAutomationPeer.CreatePeerForElement(m).GetName());
            m.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(m.Animating);
            m.IsVisible = true;
            m.Value = 0.5;
            Assert.False(m.Animating);
            w.Close();
        }
        finally { ThemeFollower.MotionOverride = null; }
    });
}

public class StatTilesTests
{
    [Fact]
    public Task TilesAreDividedAndNamed() => Headless.Run(() =>
    {
        var tiles = new StatTiles { Tiles = { new StatTile { Value = "3.4 GB", Label = "Input" }, new StatTile { Value = "29 %", Label = "Ratio", Bar = 0.29 } } };
        var w = KitHost.Show(tiles);
        Assert.Equal(1, tiles.Tiles[0].BorderThickness.Right);
        Assert.Equal(0, tiles.Tiles[1].BorderThickness.Right);
        Assert.Equal("Input: 3.4 GB", AutomationProperties.GetName(tiles.Tiles[0]));
        Assert.True(tiles.Tiles[1].GetVisualDescendants().OfType<Meter>().Single().IsVisible);
        w.Close();
    });
}

public class EmptyStateTests
{
    [Fact]
    public Task TheEmptyStateHighlightsAndHidesOnceTheListHasRows() => Headless.Run(() =>
    {
        var rows = new Avalonia.Collections.AvaloniaList<string>();
        var empty = new EmptyState { Title = "No files yet", HighlightTitle = "Release to add", Hint = "Drop files here." };
        var list = new OsmiumList
        {
            Height = 200, EmptyState = empty, ItemsSource = rows,
            Columns = [new OsmiumListColumn<string>("Name", s => s, string.CompareOrdinal, ColumnClass.Flex)],
        };
        var w = KitHost.Show(list);
        Assert.True(empty.IsVisible);
        list.DropHighlight = true;
        Assert.Equal("Release to add", empty.ShownTitle);
        list.DropHighlight = false;
        Assert.Equal("No files yet", empty.ShownTitle);
        rows.Add("a.txt");
        Dispatcher.UIThread.RunJobs();
        Assert.False(empty.IsVisible);
        w.Close();
    });
}

public class SecretBoxTests
{
    [Fact]
    public Task ItsTextNeverReachesAutomation() => Headless.Run(() =>
    {
        var box = new SecretBox { Text = "hunter2" };
        var w = KitHost.Show(box);
        var peer = ControlAutomationPeer.CreatePeerForElement(box);
        Assert.Equal(AutomationControlType.Edit, peer.GetAutomationControlType());
        Assert.Null(peer.GetProvider<IValueProvider>());
        Assert.DoesNotContain("hunter2", peer.GetName() ?? "", StringComparison.Ordinal);
        w.Close();
    });

    [Theory]
    [InlineData(Key.C, KeyModifiers.Control)]
    [InlineData(Key.X, KeyModifiers.Control)]
    [InlineData(Key.Insert, KeyModifiers.Control)]
    [InlineData(Key.Delete, KeyModifiers.Shift)]
    public Task CopyAndCutKeysAreRefused(Key key, KeyModifiers modifiers) => Headless.Run(() =>
    {
        var box = new SecretBox { Text = "hunter2" };
        var w = KitHost.Show(box);
        box.SelectAll();
        var e = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
        box.RaiseEvent(e);
        Assert.True(e.Handled);
        Assert.Equal("hunter2", box.Text);
        w.Close();
    });

    [Fact]
    public Task CopyByCommandIsRefusedAndNothingIsKeptOrLearnt() => Headless.Run(() =>
    {
        var box = new SecretBox { Text = "hunter2", Reveal = true };
        var w = KitHost.Show(box);
        var copying = new RoutedEventArgs(TextBox.CopyingToClipboardEvent);
        box.RaiseEvent(copying);
        Assert.True(copying.Handled);
        var cutting = new RoutedEventArgs(TextBox.CuttingToClipboardEvent);
        box.RaiseEvent(cutting);
        Assert.True(cutting.Handled);
        Assert.False(box.IsUndoEnabled);
        Assert.False(InputMethod.GetIsInputMethodEnabled(box));
        Assert.True(box.Reveal);
        w.Content = null;
        Dispatcher.UIThread.RunJobs();
        Assert.False(box.Reveal);
        box.Clear();
        Assert.True(string.IsNullOrEmpty(box.Text));
        w.Close();
    });
}

public class MiddleEllipsisTests
{
    [Fact]
    public Task ALongPathKeepsItsStartAndItsFileName() => Headless.Run(() =>
    {
        const string path = @"C:\Users\someone\Documents\Projects\2026\Quarterly reports\report-final.osa";
        var text = new MiddleEllipsis { FullText = path, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        var w = KitHost.Show(text);
        Assert.Contains("…", text.Text, StringComparison.Ordinal);
        Assert.StartsWith(@"C:\", text.Text, StringComparison.Ordinal);
        Assert.EndsWith("report-final.osa", text.Text, StringComparison.Ordinal);
        Assert.Equal(path, AutomationProperties.GetName(text));
        Assert.Equal(path, ToolTip.GetTip(text));
        w.Close();
    });
}

public class MiddleEllipsisCutTests
{
    /// <summary>The text when each character is one unit wide and <paramref name="width"/> units fit.</summary>
    private static string Fit(string full, int width) => MiddleEllipsis.Fit(full, width, t => t.Length);

    [Theory]
    [InlineData(@"C:\Users\a<U+202E>bcdefgh\report.osa", 25)]
    [InlineData(@"C:\Users\a<U+202E>bcdefgh\report.osa", 28)]
    [InlineData(@"C:\Users\a\u001bcdefgh\report.osa", 24)]
    [InlineData(@"C:\Users\a\u001bcdefgh\report.osa", 26)]
    [InlineData("abcdefghij<U+E0001>klmnopqrstuvwxyz", 18)]
    [InlineData("abcdefghijkl<U+202E>mnopqrstuvwxyz", 20)]
    [InlineData(@"abcdefghij\u001bklmnopqrstuvwxyz", 29)]
    [InlineData("abcdefg\U0001F600hijklmn", 15)]
    [InlineData("ab\U0001F600cdefghijklmnopqrstu", 16)]
    public void NeitherSideOfTheEllipsisCutsAMarkerOrASurrogatePair(string full, int width)
    {
        var shown = Fit(full, width);
        Assert.True(shown.Length <= width, shown);
        int dot = shown.IndexOf('…', StringComparison.Ordinal);
        Assert.True(dot >= 0, shown);
        string head = shown[..dot], tail = shown[(dot + 1)..];
        Assert.StartsWith(head, full, StringComparison.Ordinal);
        Assert.EndsWith(tail, full, StringComparison.Ordinal);
        Assert.True(CutsNothing(full, head.Length), shown);
        Assert.True(CutsNothing(full, full.Length - tail.Length), shown);
    }

    /// <summary>A cut at <paramref name="at"/> is between two characters and outside every marker.</summary>
    private static bool CutsNothing(string full, int at)
    {
        if (at > 0 && at < full.Length && char.IsLowSurrogate(full[at])) return false;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(full, @"\\u[0-9a-f]{4}|<U\+[0-9A-F]{4,6}>"))
            if (m.Index < at && at < m.Index + m.Length) return false;
        return true;
    }
}

public class LayoutAuditTests
{
    [Fact]
    public Task EachKindOfFindingIsFound() => Headless.Run(() =>
    {
        var clipped = new Border { Width = 50, Height = 30, ClipToBounds = true, Child = new Border { Width = 120, Height = 30, Background = Brushes.Red } };
        var trimmed = new TextBlock { Text = "A long sentence that cannot fit", Width = 60, TextTrimming = TextTrimming.CharacterEllipsis };
        var unnamed = new Button { Content = new Controls.Icon { Kind = "Search" } };
        var tiny = new Button { Content = "x", MinWidth = 0, MinHeight = 0, Width = 12, Height = 12, Padding = new Thickness(0) };
        var brand = new TextBlock { Text = "日本", Classes = { "title" } };
        var pair = new Border
        {
            Background = new SolidColorBrush(Tokens.ColorOf(ColorToken.Sunk, false)),
            Child = new TextBlock { Text = "Accent words on a sunk fill", Foreground = new SolidColorBrush(Tokens.ColorOf(ColorToken.AccentText, false)) },
        };
        var panel = new StackPanel { Children = { clipped, trimmed, unnamed, tiny, brand, pair } };
        var w = KitHost.Show(panel, 600, 500);
        var findings = LayoutAudit.Run(w);
        foreach (var kind in new[] { "(a)", "(b)", "(c)", "(d)", "(e)", "(f)" })
            Assert.True(findings.Any(f => f.StartsWith(kind, StringComparison.Ordinal)), $"no {kind} finding:\n{string.Join("\n", findings)}");
        w.Close();
    });

    [Fact]
    public void TheKitsDialogsAreStrict()
    {
        Assert.True(LayoutAudit.IsStrict(typeof(Dialogs.MessageDialog)));
        Assert.True(LayoutAudit.IsStrict(typeof(Passwords.PasswordDialog)));
    }
}
