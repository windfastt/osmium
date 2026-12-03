using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;

namespace Osmium.Ui.Controls;

/// <summary>
/// The masked text box every password and key in the app uses. Its automation peer reports a password box and never
/// its value; Copy and Cut are refused (commands, context menu and keys), paste is allowed; no undo stack keeps copies;
/// the input method is off; the reveal toggle (<see cref="Reveal"/>) shows the text only while on and is turned off
/// when the box leaves its window. <see cref="TextBox.Clear"/> drops the text.
/// </summary>
public sealed class SecretBox : TextBox
{
    public SecretBox()
    {
        PasswordChar = '•';
        IsUndoEnabled = false;
        InputMethod.SetIsInputMethodEnabled(this, false);
    }

    protected override Type StyleKeyOverride => typeof(TextBox);

    /// <summary>Shows the text while true.</summary>
    public bool Reveal
    {
        get => RevealPassword;
        set => RevealPassword = value;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if ((ctrl && e.Key is Key.C or Key.X or Key.Insert) || (shift && e.Key == Key.Delete))
        {
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        Reveal = false;
        base.OnDetachedFromVisualTree(e);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SecretBoxPeer(this);

    /// <summary>A password box for UI Automation: no value pattern value, ever.</summary>
    private sealed class SecretBoxPeer(SecretBox owner) : TextBoxAutomationPeer(owner)
    {
        protected override bool IsContentElementCore() => true;
        protected override string? GetNameCore() => base.GetNameCore();
    }
}
