using Avalonia.Controls;
using Avalonia.LogicalTree;
using Osmium.Desktop.Settings;
using Osmium.Ui.Pages;
using Osmium.Ui.Settings;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Tests.Pages;

/// <summary>The Settings page against a tray: Apply sends only the edits, and changes made elsewhere show up without
/// hiding or dropping edits made here.</summary>
[Collection(nameof(Shell.ShellTests))]
public class SettingsHostTests
{
    private static async Task<(FakeHost Host, MainWindow Window, SettingsPage Page)> OpenAsync()
    {
        var host = new FakeHost();
        await PageShots.Until(() => host.Link.Settings.Current is not null);
        var w = PageShots.Open(PageNames.Settings, host: host.Link);
        return (host, w, w.Page<SettingsPage>(PageNames.Settings));
    }

    private static TextBox Box(SettingsRenderer.Row row) => row.Editor as TextBox ?? row.Editor.GetLogicalDescendants().OfType<TextBox>().First();

    [Fact]
    public Task ApplySendsOnlyTheEditedSettingsAndKeepsChangesMadeElsewhere() => Headless.Run(async () =>
    {
        var (host, w, page) = await OpenAsync();
        await page.ShowCategory("General");
        var open = (CheckBox)page.Renderer.Rows.Single(r => r.D.Key == "General.OpenFolderWhenDone").Editor;
        open.IsChecked = true;
        PageShots.Pump();
        // Meanwhile the tray menu turns notifications off.
        host.ChangeElsewhere(s => s.General.Notifications = NotificationMode.None);
        await PageShots.Until(() => page.Working.General.Notifications == NotificationMode.None);
        Assert.True(page.Working.General.OpenFolderWhenDone); // the edit here stays
        await page.ApplyAsync();
        await PageShots.Until(() => host.Settings.General.OpenFolderWhenDone);
        Assert.Equal(NotificationMode.None, host.Settings.General.Notifications);
        var change = host.Received.OfType<Desktop.Link.ApplySettings>().Single().Change;
        Assert.Equal(["General.OpenFolderWhenDone"], change.EditedKeys);
        Assert.False(page.HasUnsavedChanges);
        Assert.True(page.SavedNote.IsVisible);
        w.Close();
    });

    [Fact]
    public Task AnOutsideSaveDropsRejectedInputOfThatSettingAndUnmarksEqualEdits() => Headless.Run(async () =>
    {
        var (host, w, page) = await OpenAsync();
        await page.ShowCategory("Cluster");
        var port = page.Renderer.Rows.Single(r => r.D.Key == "Cluster.WorkerPort");
        Box(port).Text = "not a port";
        PageShots.Pump();
        Assert.Contains("Cluster.WorkerPort", page.Renderer.RejectedKeys);
        host.ChangeElsewhere(s => s.Cluster.WorkerPort = 47000);
        await PageShots.Until(() => page.Working.Cluster.WorkerPort == 47000);
        Assert.DoesNotContain("Cluster.WorkerPort", page.Renderer.RejectedKeys);
        Assert.False(page.HasUnsavedChanges);
        var again = page.Renderer.Rows.Single(r => r.D.Key == "Cluster.WorkerPort");
        Assert.Equal("47000", Box(again).Text);

        // An edit that the outside change makes equal to the saved value is no longer an edit.
        await page.ShowCategory("General");
        var open = (CheckBox)page.Renderer.Rows.Single(r => r.D.Key == "General.OpenFolderWhenDone").Editor;
        open.IsChecked = true;
        PageShots.Pump();
        Assert.True(page.HasUnsavedChanges);
        host.ChangeElsewhere(s => s.General.OpenFolderWhenDone = true);
        await PageShots.Until(() => !page.HasUnsavedChanges);
        w.Close();
    });

    [Fact]
    public Task TheClusterKeyIsFetchedOnlyForShowAndTravelsOnlyWhenEdited() => Headless.Run(async () =>
    {
        var settings = new OsmiumSettings();
        using (var k = Core.Distributed.ClusterKey.Generate()) settings.Cluster.ClusterKey = k.ToString();
        var host = new FakeHost(settings);
        await PageShots.Until(() => host.Link.Settings.ClusterKeySet);
        var w = PageShots.Open(PageNames.Settings, host: host.Link);
        var page = w.Page<SettingsPage>(PageNames.Settings);
        Assert.Equal("", page.Working.Cluster.ClusterKey);
        await page.ShowCategory("Cluster");
        Assert.Equal(0, host.Count<Desktop.Link.RevealClusterKey>());
        // Applying another edit sends no key.
        var lend = (CheckBox)page.Renderer.Rows.Single(r => r.D.Key == "Cluster.UseWorkers").Editor;
        lend.IsChecked = !lend.IsChecked;
        PageShots.Pump();
        await page.ApplyAsync();
        await PageShots.Until(() => host.Count<Desktop.Link.ApplySettings>() == 1);
        Assert.DoesNotContain("Cluster.ClusterKey", host.Received.OfType<Desktop.Link.ApplySettings>().Single().Change.EditedKeys);
        Assert.Equal(settings.Cluster.ClusterKey, host.Settings.Cluster.ClusterKey);
        w.Close();
    });
}
