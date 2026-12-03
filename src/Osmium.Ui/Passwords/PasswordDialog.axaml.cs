using Avalonia.Controls;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;

namespace Osmium.Ui.Passwords;

/// <summary>
/// The password dialog: the prompt, a <see cref="SecretBox"/> (and a second one to confirm a new password), OK and
/// Cancel. <see cref="Password"/> is the password after OK, without control characters; null after Cancel.
/// </summary>
[LayoutStrict]
public partial class PasswordDialog : ThemedDialog
{
    private readonly SecretBox _box = new();

    public PasswordDialog() : this("", confirm: false) { }

    public PasswordDialog(string prompt, bool confirm) : this(prompt, confirm, retry: false) { }

    /// <param name="retry">The last password was wrong: says so above the box.</param>
    internal PasswordDialog(string prompt, bool confirm, bool retry)
    {
        InitializeComponent();
        Prompt = prompt;
        var panel = new StackPanel { Spacing = 8, Children = { new TextBlock { Text = prompt, Classes = { "user" } }, _box } };
        if (retry) panel.Children.Insert(0, new TextBlock { Text = "That password was wrong. Try again." });
        if (confirm) panel.Children.Add(new SecretBox());
        Body = panel;
        AddButton("Cancel", () => { Password = null; Close(); }, isCancel: true);
        AddButton("OK", () => { Password = _box.Text; Close(); }, isDefault: true, primary: true);
    }

    public string Prompt { get; }

    /// <summary>The password after OK; null after Cancel.</summary>
    public string? Password { get; private set; }

    /// <summary>Shows the dialog and returns the password, or null when cancelled (and under <see cref="Ui.Unattended"/>).</summary>
    public static Task<string?> AskAsync(string prompt, bool confirm) => AskAsync(prompt, confirm, retry: false);

    /// <summary><see cref="AskAsync(string, bool)"/> after a wrong password.</summary>
    internal static async Task<string?> AskAsync(string prompt, bool confirm, bool retry)
    {
        if (Ui.Unattended is not null) return null;
        var dialog = new PasswordDialog(prompt, confirm, retry);
        await dialog.ShowModalAsync();
        return dialog.Password;
    }
}
