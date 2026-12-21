using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Host;
using Osmium.Ui.Pages;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Tests.Shell;

/// <summary>The shell's and the kit's public surface works headless: every page opens, the dialogs answer as their
/// contract says, and every kit control lays out.</summary>
public class ShellContractTests
{
    [Fact]
    public Task EveryPageOpensInNavigationOrder() => Headless.Run(() =>
    {
        var w = new MainWindow(HostLink.Offline());
        w.Show();
        foreach (var page in PageNames.All)
        {
            w.Navigate(page);
            Assert.Equal(page, w.CurrentPage);
        }
        Assert.IsType<CompressPage>(w.Page<Control>(PageNames.Compress));
        Assert.Empty(w.PagesWithUnsavedChanges());
        w.SetPageVisible(PageNames.Lab, false);
        w.Navigate(PageNames.Lab);
        Assert.Equal(PageNames.Compress, w.CurrentPage);
        w.Close();
    });

    [Fact]
    public void KeyboardShortcutsOpenPagesSettingsAndExit()
    {
        for (int d = 0; d < 8; d++)
        {
            Assert.Equal(PageNames.All[d], MainWindow.ShortcutFor(Avalonia.Input.Key.D1 + d, Avalonia.Input.KeyModifiers.Control));
            Assert.Equal(PageNames.All[d], MainWindow.ShortcutFor(Avalonia.Input.Key.NumPad1 + d, Avalonia.Input.KeyModifiers.Control));
        }
        Assert.Equal(PageNames.Settings, MainWindow.ShortcutFor(Avalonia.Input.Key.OemComma, Avalonia.Input.KeyModifiers.Control));
        Assert.Equal(MainWindow.ExitShortcut, MainWindow.ShortcutFor(Avalonia.Input.Key.Q, Avalonia.Input.KeyModifiers.Control));
        Assert.Null(MainWindow.ShortcutFor(Avalonia.Input.Key.D9, Avalonia.Input.KeyModifiers.Control));
        Assert.Null(MainWindow.ShortcutFor(Avalonia.Input.Key.D1, Avalonia.Input.KeyModifiers.None));
        Assert.Null(MainWindow.ShortcutFor(Avalonia.Input.Key.Q, Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Shift));
    }

    [Fact]
    public Task TheShellRendersInBothThemes() => Headless.Run(() =>
    {
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            var w = new MainWindow(HostLink.Offline()) { Width = 1040, Height = 760, RequestedThemeVariant = theme };
            w.Show();
            Render.Shoot(w, "shell-pages-compress");
            Assert.NotNull(w.CaptureRenderedFrame());
            w.Close();
        }
    });

    [Fact]
    public Task MessageDialogsDefaultToTheAnswerThatWritesNothing() => Headless.Run(() =>
    {
        var confirm = Ui.BuildMessage(MessageKind.Question, "Delete it?", "Osmium", "Yes", "No");
        Assert.Equal("No", confirm.DefaultButton.Content);
        Assert.True(confirm.Buttons.Single(b => b.IsCancel).Content is "No");
        var ask = Ui.BuildMessage(MessageKind.Warning, "photos.zip expands to more than 1,000 times its size (about 1.2 TB). Archives like this are sometimes made to fill the disk. Extract anyway?",
            "Osmium", "Extract anyway", "Stop");
        Assert.Equal("Stop", ask.DefaultButton.Content);
        var yesFirst = Ui.BuildMessage(MessageKind.Warning, "Continue?", "Osmium", "Continue", "Stop", yesIsDefault: true);
        Assert.Equal("Continue", yesFirst.DefaultButton.Content);
        var info = Ui.BuildMessage(MessageKind.Info, "Done.", "Osmium", null, null);
        Assert.Equal("OK", Assert.Single(info.Buttons).Content);
    });

    [Fact]
    public Task UnattendedQuestionsAnswerNoAndReportTheText() => Headless.Run(async () =>
    {
        var seen = new List<string>();
        var before = Ui.Unattended;
        Ui.Unattended = seen.Add;
        try
        {
            Assert.False(await Ui.ConfirmAsync("Exit?"));
            Assert.False(await Ui.AskAsync("Extract anyway?", "Extract anyway", "Stop"));
            Assert.Null(await Ui.PickFolderAsync("Folder"));
            Assert.Null(await Passwords.PasswordDialog.AskAsync("Password", confirm: false));
            Assert.Equal(["Exit?", "Extract anyway?"], seen);
        }
        finally { Ui.Unattended = before; }
    });

    [Fact]
    public Task AskFromWorkerRefusesTheUiThread() => Headless.Run(() =>
    {
        Assert.Throws<InvalidOperationException>(() => Ui.AskFromWorker("Q?", "Yes", "No"));
    });

    [Fact]
    public Task EveryKitControlLaysOut() => Headless.Run(() =>
    {
        var list = new OsmiumList
        {
            Columns =
            [
                new OsmiumListColumn<string>("Name", s => s, string.CompareOrdinal, ColumnClass.Flex),
                new OsmiumListColumn<string>("Length", s => s.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), (a, b) => a.Length.CompareTo(b.Length), ColumnClass.Number, 80),
            ],
            ItemsSource = new[] { "beta", "alpha", "gamma" },
            EmptyState = new EmptyState { Title = "No files yet", Hint = "Drop files here." },
            Height = 200,
        };
        var panel = new StackPanel
        {
            Children =
            {
                new PageHeader { Spec = "3 files", Title = "Compress", Lede = "Drop files or folders here." },
                new Card { Header = "Summary", Content = new TextBlock { Text = "Body" } },
                new Tag { Text = "Verified", Kind = TagKind.Success },
                new Banner { Text = "Something to know.", Kind = BannerKind.Warning, ActionText = "Show" },
                new Meter { Value = 0.35, State = MeterState.Paused, Width = 200 },
                new StatTiles { Tiles = { new StatTile { Value = "1.2 GB", Label = "Input" }, new StatTile { Value = "29 %", Label = "Ratio", Bar = 0.29 } } },
                new SegmentedChoice { Items = ["Fast", "Balanced", "Max"], SelectedIndex = 1 },
                new MiddleEllipsis { FullText = @"C:\Users\someone\Documents\Projects\2026\report-final.osa", Width = 160 },
                new SecretBox(),
                new Icon { Kind = "Archive" },
                list,
            },
        };
        var w = new Window { Width = 900, Height = 900, Content = panel };
        w.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["alpha", "beta", "gamma"], list.Rows.Cast<string>().OrderBy(s => s));
        list.SortBy(list.Columns[0]);
        Assert.Equal(["alpha", "beta", "gamma"], list.Rows.Cast<string>());
        list.SortBy(list.Columns[0]);
        Assert.Equal(["gamma", "beta", "alpha"], list.Rows.Cast<string>());
        Assert.False(list.EmptyState!.IsVisible);
        Assert.Equal("paused at 35 %", ((Meter)panel.Children[4]).Spoken);
        Assert.NotNull(w.CaptureRenderedFrame());
        w.Close();
    });
}
