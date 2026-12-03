using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Ui.Controls;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Dialogs;

/// <summary>The kind of a message dialog: its glyph and colour (information AccentInk, error Danger, question and
/// warning WarningText); the words always carry the meaning.</summary>
public enum MessageKind { Info, Error, Question, Warning }

/// <summary>
/// A message dialog (<see cref="Ui.InfoAsync"/>, <see cref="Ui.ErrorAsync"/>, <see cref="Ui.ConfirmAsync"/>,
/// <see cref="Ui.AskAsync"/>): a glyph in the kind's colour, the text in Body wrapping at 480 DIPs, the title as the
/// caption, and one (OK) or two buttons. With two, the second (<c>no</c>) is the default and Esc answers it, unless the
/// caller makes <c>yes</c> the default. <see cref="Answer"/> is true only when <c>yes</c> was pressed.
/// </summary>
[LayoutStrict]
public sealed partial class MessageDialog : ThemedDialog
{
    internal MessageDialog(MessageKind kind, string text, string title, string? yes, string? no, bool yesIsDefault = false, string? path = null)
    {
        Path = path;
        Kind = kind;
        Text = text;
        Title = title;
        var glyph = new Avalonia.Controls.Shapes.Path
        {
            Width = 24, Height = 24, Stretch = Stretch.Uniform, StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Top,
            Data = kind switch
            {
                MessageKind.Error => Controls.Icon.Geometry("Error"),
                MessageKind.Info => Controls.Icon.Geometry("Info"),
                _ => Controls.Icon.Geometry("Warning"),
            },
        };
        glyph.Bind(Shape.StrokeProperty, this.GetResourceObservable(kind switch
        {
            MessageKind.Error => Tokens.Danger,
            MessageKind.Info => Tokens.AccentInk,
            _ => Tokens.WarningText,
        }));
        var message = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 480 };
        Control words = message;
        if (path is not null)
        {
            // The path on its own line in the mono role, wrapping only after a separator; it is read aloud and copied
            // as it is.
            var line = new TextBlock { Text = PathText.Breakable(path), TextWrapping = TextWrapping.Wrap, MaxWidth = 480, Classes = { "mono" } };
            Avalonia.Automation.AutomationProperties.SetName(line, path);
            words = new StackPanel { Spacing = 8, Children = { message, line } };
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { glyph, words } };
        Body = row;
        if (yes is null)
        {
            AddButton("OK", () => { Answer = true; Close(); }, isDefault: true, isCancel: true, primary: true);
        }
        else
        {
            AddButton(yes, () => { Answer = true; Close(); }, isDefault: yesIsDefault, primary: yesIsDefault);
            AddButton(no ?? "No", () => { Answer = false; Close(); }, isDefault: !yesIsDefault, isCancel: true, primary: !yesIsDefault);
        }
    }

    public MessageKind Kind { get; }
    public string Text { get; }

    /// <summary>The path the message is about, shown on its own line (null: none).</summary>
    public string? Path { get; }

    /// <summary>True when the dialog was answered with its first word (or OK).</summary>
    public bool Answer { get; private set; }

    /// <summary>The button Enter presses.</summary>
    public Button DefaultButton => Buttons.First(b => b.IsDefault);

    /// <summary>What Ctrl+C copies: the title, the text and the buttons' words, as Windows' own message boxes do.</summary>
    public string CopyText =>
        string.Join(Environment.NewLine, new[] { Title, "", Text, Path, "", string.Join("   ", Buttons.Select(b => b.Content as string)) }.OfType<string>());

    protected override void OnKeyDown(Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.C && e.KeyModifiers == Avalonia.Input.KeyModifiers.Control && Clipboard is { } clipboard)
        {
            _ = Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, CopyText);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // The system sound of the kind, as Windows' message boxes play it.
        if (OperatingSystem.IsWindows())
            _ = MessageBeep(Kind switch { MessageKind.Error => 0x10u, MessageKind.Info => 0x40u, MessageKind.Question => 0x20u, _ => 0x30u });
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool MessageBeep(uint type);
}
