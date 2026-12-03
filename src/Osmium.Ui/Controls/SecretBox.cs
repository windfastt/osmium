using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;

namespace Osmium.Ui.Controls;

/// <summary>
/// The masked text box every password and key in the app uses. Its automation peer is an edit field that offers no
/// value pattern, so the text never reaches UI Automation; Copy and Cut are refused (commands, context menu and keys:
/// Ctrl+C, Ctrl+X, Ctrl+Insert, Shift+Delete), paste is allowed; no undo stack keeps copies; the input method is off
/// and the field says it holds a password; the reveal toggle (<see cref="Reveal"/>) shows the text only while on and is
/// turned off when the box leaves its window. <see cref="TextBox.Clear"/> drops the text.
/// </summary>
public sealed class SecretBox : TextBox
{
    public SecretBox()
    {
        PasswordChar = '•';
        IsUndoEnabled = false;
        InputMethod.SetIsInputMethodEnabled(this, false);
        TextInputOptions.SetContentType(this, TextInputContentType.Password);
        AddHandler(CopyingToClipboardEvent, Refuse, RoutingStrategies.Bubble | RoutingStrategies.Direct, handledEventsToo: true);
        AddHandler(CuttingToClipboardEvent, Refuse, RoutingStrategies.Bubble | RoutingStrategies.Direct, handledEventsToo: true);
    }

    private static void Refuse(object? sender, RoutedEventArgs e) => e.Handled = true;

    protected override Type StyleKeyOverride => typeof(TextBox);

    /// <summary>Shows the text while true.</summary>
    public bool Reveal
    {
        get => RevealPassword;
        set => RevealPassword = value;
    }

    /// <summary>The keys that copy or cut: refused before the text box sees them.</summary>
    internal static bool IsCopyOrCut(KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        return (ctrl && e.Key is Key.C or Key.X or Key.Insert) || (shift && e.Key == Key.Delete);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (IsCopyOrCut(e))
        {
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Reveal = false;
        base.OnDetachedFromVisualTree(e);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SecretBoxPeer(this);

    /// <summary>An edit field for UI Automation that implements no value pattern: its text cannot be read.</summary>
    internal sealed class SecretBoxPeer(SecretBox owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;
        protected override string GetClassNameCore() => "SecretBox";
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
    }
}
