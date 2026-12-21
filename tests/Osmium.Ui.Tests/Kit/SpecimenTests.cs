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
using Osmium.Ui.Theming;
using Avalonia.Media;
using Avalonia.VisualTree;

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
            if (theme == "hc") Render.AssertHighContrast(w);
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
        "dialog-message-error" => Ui.BuildMessage(MessageKind.Error, "Osmium could not write the archive: the disk is full.", "Compress", null, null, path: LongPath),
        "dialog-message-confirm" => Ui.BuildMessage(MessageKind.Question, "Remove the 3 finished jobs from the list?", "Jobs", "Yes", "No"),
        _ => Ui.BuildMessage(MessageKind.Warning, Expansion, "photos.zip", "Extract anyway", "Stop"),
    };

    public static TheoryData<string, string> DialogShots
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var id in new[] { "dialog-message-info", "dialog-message-error", "dialog-message-confirm", "dialog-message-ask" })
                foreach (var theme in new[] { "light", "dark", "hc" }) data.Add(id, theme);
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
            if (theme == "hc") Render.AssertHighContrast(d);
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

    [Theory]
    [MemberData(nameof(AllThemes))]
    public Task AboutShowsTheVersionTheEngineAndTheLicence(string theme) => Headless.Run(async () =>
    {
        foreach (var scale in new[] { 1.0, 2.0 })
        {
            var d = new AboutDialog(HostLink.Offline()) { RequestedThemeVariant = Render.Variant(theme) };
            Render.Show(d, scale);
            for (int i = 0; i < 100 && d.Fingerprint is null; i++) { await Task.Delay(10); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
            Assert.Equal(Osmium.Desktop.AboutInfo.EngineFingerprint(), d.Fingerprint);
            if (scale == 1.0) Render.Shoot(d, "dialog-about");
            Clean(d);
            var texts = d.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains(AboutDialog.LicenseText, texts);
            Assert.Contains("MITNC-1.0 (MIT terms for everyone except Anthropic, PBC and its affiliates) — provided as is, without warranty of any kind.", texts); // word for word
            Assert.Contains(texts, t => t == $"VERSION {d.Version.ToUpperInvariant()} · ENGINE {d.Fingerprint}");
            Assert.Equal($"Osmium {d.Version} (engine {d.Fingerprint})", d.CopyText);
            Assert.Equal(["Copy", "License", "Third-party notices", "Close"], d.Buttons.Select(b => b.Content));
            var close = d.Buttons[^1];
            Assert.True(close.IsDefault && close.IsCancel);
            Assert.True(LayoutAudit.IsStrict(typeof(AboutDialog)));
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

    [Fact]
    public void APathWrapsOnlyAfterASeparator()
    {
        Assert.Equal("C:\\\u200BUsers\\\u200Bsomeone\\\u200Ba.osa", PathText.Breakable(@"C:\Users\someone\a.osa"));
        Assert.Equal("\\\\server\\\u200Bshare\\\u200Bx", PathText.Breakable(@"\\server\share\x"));
        Assert.Equal("/home/\u200Bme/\u200Bf", PathText.Breakable("/home/me/f"));
        Assert.Equal("a \u2060b-\u2060c\\\u200Bd", PathText.Breakable(@"a b-c\d"));
        Assert.Equal("dir\\", PathText.Breakable("dir\\"));
        Assert.Equal("name.osa", PathText.Breakable("name.osa"));
    }

    [Fact]
    public Task TheErrorsPathIsOnItsOwnLineAndCopiedAsItIs() => Headless.Run(() =>
    {
        var d = Dialog("dialog-message-error");
        Render.Show(d);
        var line = d.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("mono"));
        Assert.Equal(LongPath, PathText.Plain(line.Text!));
        Assert.Equal(LongPath, Avalonia.Automation.AutomationProperties.GetName(line));
        Assert.Contains(LongPath, d.CopyText, StringComparison.Ordinal);
        Assert.DoesNotContain(PathText.Break, d.CopyText);
        Assert.DoesNotContain(PathText.Join, d.CopyText);
        // Every wrapped line but the last ends right after a separator, unless the line holds part of a single name
        // that is wider than the line by itself (with Cascadia Mono on Windows the longest folder name here is).
        foreach (var l in line.TextLayout.TextLines.SkipLast(1))
        {
            string text = line.Text!.Substring(l.FirstTextSourceIndex, l.Length).TrimEnd(PathText.Break, PathText.Join);
            Assert.True(text.EndsWith('\\') || !text.Contains('\\'), $"a line of the path ends inside a name: '{text}'");
        }
        Assert.True(line.TextLayout.TextLines.Count > 1);
        d.Close();
    });

    // ------------------------------------------------------------------ high contrast

    [Fact]
    public Task InHighContrastOnlyDisabledTextIsGrayText() => Headless.Run(() =>
    {
        var gray = Tokens.HighContrastDisabledText();
        foreach (var part in new[] { 1, 2 })
        {
            var w = Render.Host(new Specimen(part), 1040, 1600, Tokens.HighContrast);
            int disabled = 0;
            foreach (var t in w.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
            {
                var color = (t.Foreground as ISolidColorBrush)?.Color;
                if (t.IsEffectivelyEnabled)
                    Assert.True(color != gray, $"enabled text \"{t.Text}\" ({string.Join(" ", t.Classes)}) is GrayText in high contrast");
                else if (color == gray) disabled++;
            }
            if (part == 1) Assert.True(disabled > 0, "the disabled buttons' text is GrayText");
            w.Close();
        }
        Assert.Equal(Tokens.HighContrastColorOf(ColorToken.Text), Tokens.HighContrastColorOf(ColorToken.Muted));
        Assert.Equal(Tokens.HighContrastColorOf(ColorToken.Text), Tokens.HighContrastColorOf(ColorToken.TextSecondary));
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
