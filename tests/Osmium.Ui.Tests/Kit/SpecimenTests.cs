using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Osmium.Desktop.Theming;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Host;
using Osmium.Ui.Kit;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Tests.Kit;

/// <summary>The renders of the first screenshot round: the kit specimen in every theme and at the larger scalings, the
/// message dialogs, and the shell with every page at its two sizes. Each passes the layout audit and keeps its token
/// colours.</summary>
[Collection(nameof(Shell.ShellTests))]
public class SpecimenTests
{
    public static TheoryData<string> Themes => new() { "light", "dark" };
    public static TheoryData<string> AllThemes => new() { "light", "dark", "hc" };

    private static void Clean(Window w)
    {
        var findings = LayoutAudit.Run(w);
        Assert.True(findings.Count == 0, string.Join("\n", findings));
    }

    [Theory]
    [MemberData(nameof(AllThemes))]
    public Task TheSpecimenRendersAndIsClean(string theme) => Headless.Run(() =>
    {
        foreach (var part in new[] { 1, 2 })
        {
            var w = Render.Host(new Specimen(part), 1040, 1600, Render.Variant(theme));
            Render.Shoot(w, $"kit-specimen-{(part == 1 ? "a" : "b")}");
            Clean(w);
            Render.AssertToken(Render.Frame(w), w, new Point(1040 - 4, 4), ColorToken.Page, "the page behind the specimen");
            w.Close();
        }
    });

    [Theory]
    [MemberData(nameof(Themes))]
    public Task TheSpecimenIsCleanAtTheLargerScalings(string theme) => Headless.Run(() =>
    {
        foreach (var scale in new[] { 1.5, 2.0 })
            foreach (var part in new[] { 1, 2 })
            {
                var w = Render.Host(new Specimen(part), 1040, 1600, Render.Variant(theme), scale);
                Assert.Equal(scale, w.RenderScaling);
                Render.Shoot(w, $"kit-specimen-{(part == 1 ? "a" : "b")}");
                Clean(w);
                w.Close();
            }
    });

    // ------------------------------------------------------------------ message dialogs

    public const string LongPath = @"C:\Users\someone\Documents\Projects\2026\Quarterly reports and the archive of everything that belongs with them\final-final-really-final-version-with-the-long-name.osa";
    public const string Expansion = "photos.zip expands to more than 1,000 times its size (about 1.2 TB). Archives like this are sometimes made to fill the disk. Extract anyway?";

    private static MessageDialog Dialog(string id) => id switch
    {
        "dialog-message-info" => Ui.BuildMessage(MessageKind.Info, "The archive was tested: 1,204 files, no errors.", "photos.osa", null, null),
        "dialog-message-error" => Ui.BuildMessage(MessageKind.Error, "Osmium could not write " + LongPath + ". The disk is full.", "Compress", null, null),
        "dialog-message-confirm" => Ui.BuildMessage(MessageKind.Question, "Remove the 3 finished jobs from the list?", "Jobs", "Yes", "No"),
        _ => Ui.BuildMessage(MessageKind.Warning, Expansion, "photos.zip", "Extract anyway", "Stop"),
    };

    public static TheoryData<string, string> DialogShots
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var id in new[] { "dialog-message-info", "dialog-message-error", "dialog-message-confirm", "dialog-message-ask" })
                foreach (var theme in new[] { "light", "dark" }) data.Add(id, theme);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(DialogShots))]
    public Task TheMessageDialogsRenderThemedAndCleanWithASafeDefault(string id, string theme) => Headless.Run(() =>
    {
        foreach (var scale in new[] { 1.0, 1.5, 2.0 })
        {
            var d = Dialog(id);
            d.RequestedThemeVariant = Render.Variant(theme);
            Render.Show(d, scale);
            if (scale == 1.0) Render.Shoot(d, id);
            Clean(d);
            if (scale == 1.0) Render.AssertToken(Render.Frame(d), d, new Point(4, 4), ColorToken.Page, "the dialog's page");
            Assert.True(d.Bounds.Width <= 480 + 24 * 2 + 24 + 16 + 2, $"{id} is {d.Bounds.Width} wide: the text wraps at 480");
            switch (id)
            {
                case "dialog-message-confirm":
                    Assert.Equal("No", d.DefaultButton.Content);
                    Assert.True(d.Buttons.Single(b => b.IsCancel).IsDefault);
                    break;
                case "dialog-message-ask":
                    Assert.Equal(["Extract anyway", "Stop"], d.Buttons.Select(b => b.Content));
                    Assert.Equal("Stop", d.DefaultButton.Content);
                    break;
                default:
                    Assert.Equal("OK", d.DefaultButton.Content);
                    break;
            }
            var tree = Render.Automation(d);
            foreach (var b in d.Buttons) Assert.Contains((AutomationControlType.Button, (string)b.Content!), tree);
            d.Close();
        }
    });

    [Fact]
    public Task EscAnswersTheSafeWordAndCtrlCCopiesTheMessage() => Headless.Run(() =>
    {
        var d = Dialog("dialog-message-ask");
        Render.Show(d);
        Assert.Contains("Extract anyway   Stop", d.CopyText, StringComparison.Ordinal);
        Assert.StartsWith("photos.zip", d.CopyText, StringComparison.Ordinal);
        d.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(d.Answer);
        Assert.False(d.IsVisible);
    });

    // ------------------------------------------------------------------ the shell's pages

    [Theory]
    [MemberData(nameof(Themes))]
    public Task EveryPageRendersInTheShellAtBothSizes(string theme) => Headless.Run(() =>
    {
        foreach (var (width, height, suffix) in new[] { (1040, 760, ""), (900, 600, "-narrow") })
        {
            var w = new MainWindow(HostLink.Offline()) { Width = width, Height = height, RequestedThemeVariant = Render.Variant(theme) };
            Render.Show(w);
            foreach (var page in PageNames.All)
            {
                w.Navigate(page);
                Render.Shoot(w, $"shell-pages-{page.ToLowerInvariant()}{suffix}");
                Clean(w);
            }
            w.Close();
        }
    });
}
