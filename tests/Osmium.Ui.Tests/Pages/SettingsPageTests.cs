using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Text;
using Osmium.Ui.Controls;
using Osmium.Ui.Pages;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Tests.Pages;

/// <summary>The Settings page: its renders, plain words, confirmations, rejected input, search and unsaved edits.</summary>
[Collection(nameof(Shell.ShellTests))]
public class SettingsPageTests
{
    public static TheoryData<string> Themes => new() { "light", "dark" };

    private static SettingsPage Page(MainWindow w) => w.Page<SettingsPage>(PageNames.Settings);

    [Theory]
    [MemberData(nameof(Themes))]
    public Task TheCategoriesRenderCleanAtBothSizes(string theme) => Headless.Run(async () =>
    {
        foreach (var (width, height, suffix) in PageShots.Sizes)
        {
            var w = PageShots.Open(PageNames.Settings, width, height, theme);
            var page = Page(w);
            foreach (var category in page.CategoryNames)
            {
                await page.ShowCategory(category);
                PageShots.Pump();
                var findings = PageShots.Audit(w);
                Assert.True(findings.Count == 0, category + " " + width + ":\n" + string.Join("\n", findings));
                Assert.False(page.HasUnsavedChanges, category + ": " + string.Join(", ", page.EditedKeys.Concat(page.Renderer.Errors)));
            }
            await page.ShowCategory("General");
            PageShots.ShootClean(w, "settings-general" + suffix);
            await page.ShowCategory("Experimental");
            PageShots.ShootClean(w, "settings-experimental" + suffix);
            await page.ShowCategory("Compression");
            Assert.Contains(page.Renderer.Rows, r => r.D.Key == "Compression.BuiltInEncodersOnly" && r.Editor is CheckBox);
            Assert.Contains(page.Renderer.Rows, r => r.D.Key == "Compression.SpareCopies" && r.Editor is ComboBox
                && r.D.Choices!.SequenceEqual(["Automatic", "Always", "Never"]) && Equals(r.D.Default, SpareCopySetting.Automatic));
            PageShots.ShootClean(w, "settings-compression" + suffix);
            await page.ShowCategory("Watch folders");
            PageShots.ShootClean(w, "settings-watch" + suffix);
            await page.ShowCategory("Security");
            PageShots.ShootClean(w, "settings-security" + suffix);
            w.Close();
        }
    });

    [Theory]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public Task TheGeneralCategoryIsCleanAtTheLargerScalings(double scale) => Headless.Run(async () =>
    {
        var w = PageShots.Open(PageNames.Settings, scale: scale);
        await Page(w).ShowCategory("General");
        PageShots.ShootClean(w, "settings-general");
        w.Close();
    });

    [Fact]
    public Task NoCheckBoxSaysEnabledAndEnumsShowWords() => Headless.Run(async () =>
    {
        var w = PageShots.Open(PageNames.Settings);
        var page = Page(w);
        foreach (var category in page.CategoryNames)
        {
            await page.ShowCategory(category);
            PageShots.Pump();
            foreach (var cb in w.GetVisualDescendants().OfType<CheckBox>())
            {
                Assert.Null(cb.Content);
                Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(cb)), "a check box without a name");
            }
            foreach (var row in page.Renderer.Rows.Where(r => r.D.ValueType.IsEnum))
            {
                var combo = Assert.IsType<ComboBox>(row.Editor);
                var item = Assert.IsType<ComboBoxItem>(combo.SelectedItem);
                Assert.Equal(Humanize.Words(row.D.Get()!.ToString()!), item.Content);
            }
        }
        w.Close();
    });

    [Fact]
    public Task AnEnumChoiceSavesItsRawName() => Headless.Run(async () =>
    {
        var w = PageShots.Open(PageNames.Settings);
        var page = Page(w);
        await page.ShowCategory("General");
        var row = page.Renderer.Rows.Single(r => r.D.Key == "General.CloseButton");
        var combo = (ComboBox)row.Editor;
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().Single(i => (string)i.Tag! == "Exit");
        Assert.Equal(CloseAction.Exit, page.Working.General.CloseButton);
        Assert.Contains("General.CloseButton", page.EditedKeys);
        Assert.True(page.UnsavedBar.IsVisible);
        // Back to the saved value: no edit is left.
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().Single(i => (string)i.Tag! == "MinimizeToTray");
        Assert.Empty(page.EditedKeys);
        Assert.False(page.UnsavedBar.IsVisible);
        w.Close();
    });

    [Fact]
    public Task ADangerousSettingAsksOnceAndStaysOffOnNo() => Headless.Run(async () =>
    {
        var asked = new List<string>();
        var before = Ui.Unattended;
        Ui.Unattended = asked.Add;
        try
        {
            var w = PageShots.Open(PageNames.Settings);
            var page = Page(w);
            await page.ShowCategory("Compression");
            var row = page.Renderer.Rows.Single(r => r.D.WarningText is not null && !r.D.WarnWhenOff && r.D.ValueType == typeof(bool));
            var box = (CheckBox)row.Editor;
            box.IsChecked = true;
            PageShots.Pump();
            Assert.Single(asked);
            Assert.StartsWith(row.D.WarningText!, asked[0]);
            Assert.False(box.IsChecked);
            Assert.Equal(false, row.D.Get());
            Assert.False(page.HasUnsavedChanges);
            w.Close();
        }
        finally { Ui.Unattended = before; }
    });

    [Fact]
    public Task VerificationIsRecommendedWhileOnAndACautionOnlyWhileOff() => Headless.Run(async () =>
    {
        var w = PageShots.Open(PageNames.Settings);
        var page = Page(w);
        await page.ShowCategory("Compression");
        var row = page.Renderer.Rows.Single(r => r.D.Key == "Compression.VerifyBlocks");
        Assert.Equal("Recommended", row.StateTag!.Text);
        Assert.Equal(TagKind.Success, row.StateTag.Kind);
        row.D.Set(false);
        page.Renderer.UpdateStates();
        Assert.Equal("Caution", row.StateTag.Text);
        Assert.Equal(TagKind.Warning, row.StateTag.Kind);
        page.Revert();
        w.Close();
    });

    [Fact]
    public Task RejectedInputSurvivesRendersAndBlocksApply() => Headless.Run(async () =>
    {
        var messages = new List<string>();
        var before = Ui.Unattended;
        Ui.Unattended = messages.Add;
        try
        {
            var w = PageShots.Open(PageNames.Settings);
            var page = Page(w);
            var numeric = SettingReflector.Describe(new OsmiumSettings()).First(d => SettingDescriptor.IsNumeric(d.ValueType) && d.VisibleWhen is null && d.EnabledWhen is null && !d.Experimental);
            await page.ShowCategory(numeric.Category);
            PageShots.Pump();
            var row = page.Renderer.Rows.Single(r => r.D.Key == numeric.Key);
            var box = row.Editor as TextBox ?? row.Editor.GetLogicalDescendants().OfType<TextBox>().First();
            box.Text = "abc";
            PageShots.Pump();
            Assert.True(row.Error.IsVisible);
            Assert.True(page.HasUnsavedChanges);
            Assert.True(page.UnsavedBar.IsVisible);
            await page.ShowCategory("General");
            await page.ShowCategory(numeric.Category);
            var again = page.Renderer.Rows.Single(r => r.D.Key == row.D.Key);
            Assert.True(again.Error.IsVisible);
            Assert.Equal("abc", (again.Editor as TextBox ?? again.Editor.GetLogicalDescendants().OfType<TextBox>().First()).Text);
            await page.ApplyAsync();
            Assert.Contains(messages, m => m.StartsWith("Correct these settings first", StringComparison.Ordinal));
            page.Revert();
            Assert.False(page.HasUnsavedChanges);
            w.Close();
        }
        finally { Ui.Unattended = before; }
    });

    [Fact]
    public Task AWatchedFolderShowsItsStateAndANestedOrRepeatedOneIsCaughtWhenAdded() => Headless.Run(async () =>
    {
        var messages = new List<string>();
        var before = Ui.Unattended;
        Ui.Unattended = messages.Add;
        try
        {
            var w = PageShots.Open(PageNames.Settings);
            var page = Page(w);
            await page.ShowCategory("Watch folders");
            string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "osm-watched"));
            string child = Path.Combine(parent, "inner");
            await page.AddWatchFolderAsync(parent);
            Assert.Empty(messages);
            Assert.Single(page.WatchList.ItemsSource!.Cast<WatchFolderConfig>());

            await page.AddWatchFolderAsync(child); // asked, and Cancel is the answer
            Assert.Contains("is inside", Assert.Single(messages), StringComparison.Ordinal);
            await page.AddWatchFolderAsync(parent + Path.DirectorySeparatorChar);
            Assert.Contains("already a watched folder", messages[^1], StringComparison.Ordinal);
            var listed = Assert.Single(page.WatchList.ItemsSource!.Cast<WatchFolderConfig>());

            // The tray's word for the folder shows in its row.
            Assert.Equal("", page.WatchState(listed));
            page.Host.WatchList.Add(new Osmium.Desktop.Link.WatchFolderState(parent, "Not watching: Too many changes at once", null, null));
            Assert.Equal("Not watching: Too many changes at once", page.WatchState(listed));
            page.Revert();
            w.Close();
        }
        finally { Ui.Unattended = before; }
    });

    [Fact]
    public Task SearchNamesCategoriesAndExplainsHiddenMatches() => Headless.Run(async () =>
    {
        var w = PageShots.Open(PageNames.Settings);
        var page = Page(w);
        await page.Search("tray");
        PageShots.ShootClean(w, "settings-search");
        Assert.NotEmpty(page.Renderer.Rows);
        Assert.All(page.Renderer.Cards, c => Assert.Contains(page.CategoryNames, n => ((string)c.Header!).StartsWith(n, StringComparison.Ordinal)));
        // A match its condition hides is shown, disabled, with the condition in words.
        await page.Search("PBKDF2");
        var hidden = page.Renderer.Rows.Single(r => r.D.Label == "PBKDF2 iterations");
        Assert.True(hidden.Root.IsVisible);
        Assert.False(hidden.Editor.IsEnabled);
        Assert.NotNull(hidden.Condition);
        Assert.True(hidden.Condition!.IsVisible);
        Assert.Contains("Compatible", hidden.Condition.Text);
        await page.Search("zzzz-nothing");
        Assert.Empty(page.Renderer.Rows);
        Assert.Contains(w.GetVisualDescendants().OfType<EmptyState>(), e => e.IsEffectivelyVisible && e.Title == "No settings match");
        w.Close();
    });

    [Fact]
    public Task TheUnsavedBarShowsOnlyWithEdits() => Headless.Run(async () =>
    {
        var w = PageShots.Open(PageNames.Settings);
        var page = Page(w);
        await page.ShowCategory("General");
        Assert.False(page.UnsavedBar.IsVisible);
        var box = (CheckBox)page.Renderer.Rows.First(r => r.D.ValueType == typeof(bool) && r.D.WarningText is null).Editor;
        box.IsChecked = !box.IsChecked;
        PageShots.Pump();
        Assert.True(page.UnsavedBar.IsVisible);
        Assert.True(page.HasUnsavedChanges);
        PageShots.ShootClean(w, "settings-unsaved");
        Assert.Equal(["Settings"], w.PagesWithUnsavedChanges());
        page.Revert();
        Assert.False(page.UnsavedBar.IsVisible);
        w.Close();
    });

    [Fact]
    public Task ThePasswordEditorsAreSecretBoxes() => Headless.Run(async () =>
    {
        var w = PageShots.Open(PageNames.Settings);
        var page = Page(w);
        await page.ShowCategory("Cluster");
        var row = page.Renderer.Rows.Single(r => r.D.Key == "Cluster.ClusterKey");
        var box = Assert.Single(((Control)row.Editor).GetVisualDescendants().OfType<SecretBox>());
        var peer = ControlAutomationPeer.CreatePeerForElement(box);
        Assert.Equal(AutomationControlType.Edit, peer.GetAutomationControlType());
        Assert.Null(peer.GetProvider<Avalonia.Automation.Provider.IValueProvider>());
        Assert.False(box.IsUndoEnabled);
        w.Close();
    });
}
