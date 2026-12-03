using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Input.TextInput;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Desktop.Security;
using Osmium.Desktop.Theming;
using Osmium.Ui.Controls;
using Osmium.Ui.Passwords;

namespace Osmium.Ui.Tests.Compress;

[Collection(nameof(PasswordDialogTests))]
[CollectionDefinition(nameof(PasswordDialogTests), DisableParallelization = true)]
public class PasswordDialogTests
{
    private const string Phrase = "granite otter velvet quay";

    private static PasswordDialog Show(PasswordDialog d, string theme, double scale = 1.0)
    {
        d.RequestedThemeVariant = Render.Variant(theme);
        Render.Show(d, scale);
        return d;
    }

    private static void AssertClean(Window w)
    {
        var findings = LayoutAudit.Run(w);
        Assert.True(findings.Count == 0, string.Join("\n", findings));
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("hc")]
    public Task ANewArchivesDialogSaysWhatItDoesAndRatesThePassword(string theme) => Headless.Run(() =>
    {
        var d = Show(new PasswordDialog("Password for photos.osa", confirm: true, retry: false, compatible: false), theme);
        Assert.Equal("Password strength: none yet", AutomationProperties.GetName(d.StrengthBar!));
        d.PasswordBox.Text = Phrase;
        d.ConfirmBox!.Text = Phrase;
        Dispatcher.UIThread.RunJobs();
        Render.Shoot(d, "dialog-password-new");
        AssertClean(d);
        var texts = d.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains(PasswordDialog.NewArchiveLine, texts);
        Assert.Contains(PasswordDialog.KeepSafeLine, texts);
        Assert.Equal(PasswordStrength.StrongWords, d.StrengthWords);
        Assert.Equal("Password strength: strong", AutomationProperties.GetName(d.StrengthBar!));
        if (theme != "hc")
        {
            var frame = Render.Frame(d);
            var bar = d.StrengthBar!;
            var first = bar.Children[0];
            Render.AssertToken(frame, d, first.TranslatePoint(new Point(4, 4), d)!.Value, ColorToken.Mark, "a reached segment");
            d.PasswordBox.Text = "sunsetharbor";
            Dispatcher.UIThread.RunJobs();
            frame = Render.Frame(d);
            Render.AssertToken(frame, d, bar.Children[^1].TranslatePoint(new Point(4, 4), d)!.Value, ColorToken.Sunk, "the segment not reached");
        }
        // OK is the one primary button, on the right.
        var ok = d.Buttons[^1];
        Assert.Equal("OK", ok.Content);
        Assert.Contains("primary", ok.Classes);
        d.Close();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task CapsLockIsSaidWhileABoxHasFocus(string theme) => Headless.Run(() =>
    {
        CapsLock.Override = true;
        try
        {
            var d = Show(new PasswordDialog("Password for photos.osa", confirm: true, retry: false, compatible: true), theme);
            d.PasswordBox.Text = "sunset";
            d.PasswordBox.Focus();
            d.UpdateCaps();
            Dispatcher.UIThread.RunJobs();
            Assert.True(d.CapsLockShown);
            Render.Shoot(d, "dialog-password-caps");
            AssertClean(d);
            Assert.Contains(PasswordDialog.CompatibleLine, d.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            d.Buttons[0].Focus();
            d.UpdateCaps();
            Assert.False(d.CapsLockShown);
            d.Close();
        }
        finally { CapsLock.Override = null; }
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("hc")]
    public Task TheRetryVariantSaysThePasswordWasWrong(string theme) => Headless.Run(() =>
    {
        var d = Show(new PasswordDialog("Password for photos.zip", confirm: false, retry: true), theme);
        Render.Shoot(d, "dialog-password-retry");
        AssertClean(d);
        var wrong = d.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "Wrong");
        Assert.Equal("Wrong password for photos.zip. Try again.", wrong.Text);
        if (theme != "hc") Assert.Equal(Theming.Tokens.ColorOf(ColorToken.Danger, theme == "dark"), ((Avalonia.Media.ISolidColorBrush)wrong.Foreground!).Color);
        d.Close();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task AnExistingArchivesDialogHasOneBox(string theme) => Headless.Run(() =>
    {
        var d = Show(new PasswordDialog("Password for photos.osa", confirm: false), theme);
        Render.Shoot(d, "dialog-password");
        AssertClean(d);
        Assert.Null(d.ConfirmBox);
        Assert.Null(d.StrengthBar);
        d.Close();
    });

    [Fact]
    public Task TheBoxesAreSecretAndClearedOnClose() => Headless.Run(() =>
    {
        var d = Show(new PasswordDialog("Password for photos.osa", confirm: true), "light");
        foreach (var box in new[] { d.PasswordBox, d.ConfirmBox! })
        {
            Assert.IsType<SecretBox>(box);
            var peer = ControlAutomationPeer.CreatePeerForElement(box);
            Assert.Equal(AutomationControlType.Edit, peer.GetAutomationControlType());
            Assert.Null(peer.GetProvider<IValueProvider>());
            Assert.False(box.IsUndoEnabled);
            Assert.False(InputMethod.GetIsInputMethodEnabled(box));
            Assert.Equal(TextInputContentType.Password, TextInputOptions.GetContentType(box));
            Assert.Equal(PasswordText.MaxLength, box.MaxLength);
        }
        Assert.Equal(["Password", "Confirm password"], new[] { d.PasswordBox, d.ConfirmBox! }.Select(b => AutomationProperties.GetName(b)));
        d.PasswordBox.Text = Phrase;
        d.PasswordBox.Reveal = true;
        var copying = new RoutedEventArgs(TextBox.CopyingToClipboardEvent);
        d.PasswordBox.RaiseEvent(copying);
        Assert.True(copying.Handled);
        d.Close();
        Assert.Equal("", d.PasswordBox.Text ?? "");
        Assert.False(d.PasswordBox.Reveal);
        Assert.Null(d.Password);
    });

    [Fact]
    public Task MismatchAndInvisibleCharactersAreSaidAndNothingIsAccepted() => Headless.Run(() =>
    {
        var d = Show(new PasswordDialog("Password for photos.osa", confirm: true), "light");
        d.PasswordBox.Text = Phrase;
        d.ConfirmBox!.Text = Phrase + "x";
        d.Buttons[^1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(PasswordText.Mismatch, d.Problem);
        Assert.True(d.IsVisible);
        d.PasswordBox.Text = "zero​width space words";
        d.ConfirmBox.Text = "zero​width space words";
        d.Buttons[^1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(PasswordText.Invisible, d.Problem);
        d.PasswordBox.Text = Phrase;
        d.ConfirmBox.Text = Phrase;
        d.Buttons[^1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Phrase, d.Password);
        Assert.False(d.IsVisible);
    });

    [Theory]
    [InlineData(true, false, 2.0)]
    [InlineData(false, true, 2.0)]
    [InlineData(true, false, 1.25)]
    public Task TheDialogIsCleanAtOtherScalings(bool confirm, bool retry, double scale) => Headless.Run(() =>
    {
        Assert.True(LayoutAudit.IsStrict(typeof(PasswordDialog)));
        var d = Show(new PasswordDialog("Password for a rather long archive name of holiday photos 2026.osa", confirm, retry), "light", scale);
        d.PasswordBox.Text = Phrase;
        Dispatcher.UIThread.RunJobs();
        AssertClean(d);
        d.Close();
    });

    [Fact]
    public Task AltGrCDoesNotCancel() => Headless.Run(() =>
    {
        var d = Show(new PasswordDialog("Password for photos.osa", confirm: false), "light");
        d.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.C, KeyModifiers = KeyModifiers.Control | KeyModifiers.Alt });
        Dispatcher.UIThread.RunJobs();
        Assert.True(d.IsVisible);
        d.Close();
    });
}
