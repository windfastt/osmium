using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Desktop;
using Osmium.Desktop.Security;
using Osmium.Desktop.Settings;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Passwords;

/// <summary>
/// The password dialog: a heading naming the archive, one <see cref="SecretBox"/> for an existing archive or two for a
/// new one (each with Show/Hide), for a new archive what the encryption does and a strength hint in words, a Caps Lock
/// warning while it is on and a box has focus, after a wrong password a line saying so, then Cancel and OK.
/// <see cref="Password"/> is the password after OK; null after Cancel. The boxes are cleared when it closes and
/// nothing it holds is logged.
/// </summary>
[LayoutStrict]
public partial class PasswordDialog : ThemedDialog
{
    public const string NewArchiveLine = "Encrypts the contents and the file names (AES-256; Argon2id makes every guess slow).";
    public const string KeepSafeLine = "A long, unique passphrase is what keeps the archive safe. Osmium cannot recover or reset a lost password.";
    public const string CompatibleLine = "Compatible protection: Osmium 0.1 can open this archive, but guessing the password costs far less.";
    public const string CapsLockLine = "Caps Lock is on";

    private readonly SecretBox _box = new() { Name = "Password", MaxLength = PasswordText.MaxLength };
    private readonly SecretBox? _confirmBox;
    private readonly bool _isNew;
    private readonly StackPanel _caps;
    private readonly TextBlock _problem = new() { Name = "Problem", TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Border[] _segments = new Border[3];
    private readonly IDisposable?[] _segmentBindings = new IDisposable?[3];
    private readonly Grid? _strengthBar;
    private readonly TextBlock? _strengthWords;
    private readonly Button _ok;

    public PasswordDialog() : this("", confirm: false) { }

    public PasswordDialog(string prompt, bool confirm) : this(prompt, confirm, retry: false) { }

    /// <param name="retry">The last password was wrong: says so above the box.</param>
    internal PasswordDialog(string prompt, bool confirm, bool retry) : this(prompt, confirm, retry, CompatibleSelected()) { }

    /// <param name="compatible">Compatible protection is selected (a new archive gets F7's extra line).</param>
    internal PasswordDialog(string prompt, bool confirm, bool retry, bool compatible)
    {
        InitializeComponent();
        Prompt = prompt;
        Retry = retry;
        _isNew = confirm;
        string? name = prompt.StartsWith("Password for ", StringComparison.Ordinal) ? prompt["Password for ".Length..] : null;

        var panel = new StackPanel { Spacing = 8 };
        panel.Bind(WidthProperty, this.GetResourceObservable("DialogTextWidth"));

        if (retry)
        {
            var wrong = new TextBlock
            {
                Name = "Wrong", Text = $"Wrong password for {name ?? "this archive"}. Try again.", TextWrapping = TextWrapping.Wrap,
                Classes = { "strong" }, VerticalAlignment = VerticalAlignment.Center,
            };
            wrong.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(Tokens.Danger));
            var icon = new Osmium.Ui.Controls.Icon { Kind = "Error", VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 8, 0) };
            icon.Bind(Osmium.Ui.Controls.Icon.ForegroundProperty, this.GetResourceObservable(Tokens.Danger));
            var row = new DockPanel { Children = { icon, wrong } };
            DockPanel.SetDock(icon, Dock.Left);
            AutomationProperties.SetName(row, wrong.Text);
            AutomationProperties.SetLiveSetting(row, AutomationLiveSetting.Assertive);
            panel.Children.Add(row);
        }

        // The heading: Osmium's words in the heading face, the archive's name in the face for names.
        var heading = new WrapPanel { Name = "Heading", Margin = new Thickness(0, 0, 0, 4) };
        if (name is not null)
        {
            heading.Children.Add(new TextBlock { Text = "Password for ", Classes = { "heading" }, VerticalAlignment = VerticalAlignment.Bottom });
            var file = new TextBlock { Text = name, Classes = { "user" }, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Bottom };
            file.Bind(TextBlock.FontSizeProperty, this.GetResourceObservable("SizeCardHeading"));
            heading.Children.Add(file);
        }
        else heading.Children.Add(new TextBlock { Text = prompt, Classes = { "heading" }, TextWrapping = TextWrapping.Wrap });
        AutomationProperties.SetName(heading, prompt);
        panel.Children.Add(heading);

        if (confirm)
        {
            panel.Children.Add(new TextBlock { Text = NewArchiveLine, TextWrapping = TextWrapping.Wrap, Classes = { "body" } });
            panel.Children.Add(new TextBlock { Text = KeepSafeLine, TextWrapping = TextWrapping.Wrap, Classes = { "caption" } });
            if (compatible) panel.Children.Add(new TextBlock { Name = "Compatible", Text = CompatibleLine, TextWrapping = TextWrapping.Wrap, Classes = { "caption" } });
        }

        panel.Children.Add(Field("Password", _box));
        if (confirm)
        {
            _confirmBox = new SecretBox { Name = "Confirm", MaxLength = PasswordText.MaxLength };
            panel.Children.Add(Field("Confirm password", _confirmBox));

            _strengthBar = new Grid { Name = "Strength", ColumnDefinitions = new ColumnDefinitions("*,4,*,4,*"), Height = 8, Margin = new Thickness(0, 4, 0, 0) };
            for (int i = 0; i < 3; i++)
            {
                _segments[i] = new Border { CornerRadius = new CornerRadius(4) };
                Grid.SetColumn(_segments[i], i * 2);
                _strengthBar.Children.Add(_segments[i]);
            }
            _strengthWords = new TextBlock { Name = "StrengthWords", TextWrapping = TextWrapping.Wrap, Classes = { "caption" } };
            panel.Children.Add(_strengthBar);
            panel.Children.Add(_strengthWords);
        }

        var capsIcon = new Osmium.Ui.Controls.Icon { Kind = "Warning", VerticalAlignment = VerticalAlignment.Center };
        capsIcon.Bind(Osmium.Ui.Controls.Icon.ForegroundProperty, this.GetResourceObservable(Tokens.WarningText));
        var capsText = new TextBlock { Text = CapsLockLine, Classes = { "strong" }, VerticalAlignment = VerticalAlignment.Center };
        capsText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(Tokens.WarningText));
        _caps = new StackPanel { Name = "CapsLock", Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false, Children = { capsIcon, capsText } };
        AutomationProperties.SetName(_caps, CapsLockLine);
        AutomationProperties.SetLiveSetting(_caps, AutomationLiveSetting.Assertive);
        panel.Children.Add(_caps);

        _problem.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(Tokens.Danger));
        AutomationProperties.SetLiveSetting(_problem, AutomationLiveSetting.Assertive);
        panel.Children.Add(_problem);

        Body = panel;
        AddButton("Cancel", Cancel, isCancel: true);
        _ok = AddButton("OK", Accept, isDefault: true, primary: true);

        foreach (var box in Boxes)
        {
            box.TextChanged += (_, _) => { UpdateStrength(); _problem.IsVisible = false; };
            box.GotFocus += (_, _) => UpdateCaps();
            box.LostFocus += (_, _) => UpdateCaps();
            box.AddHandler(KeyDownEvent, (_, _) => UpdateCaps(), RoutingStrategies.Tunnel, handledEventsToo: true);
            box.AddHandler(KeyUpEvent, (_, _) => UpdateCaps(), RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        UpdateStrength();
        Opened += (_, _) => _box.Focus(NavigationMethod.Tab);
        Closed += (_, _) => Clear();
    }

    private IEnumerable<SecretBox> Boxes => _confirmBox is null ? [_box] : [_box, _confirmBox];

    /// <summary>A label above a box, and the box with its Show/Hide button.</summary>
    private Control Field(string label, SecretBox box)
    {
        AutomationProperties.SetName(box, label);
        var reveal = new Button { Content = "Show", Classes = { "flat" }, MinWidth = 64, VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetName(reveal, "Show " + label.ToLowerInvariant());
        reveal.Click += (_, _) =>
        {
            box.Reveal = !box.Reveal;
            reveal.Content = box.Reveal ? "Hide" : "Show";
            AutomationProperties.SetName(reveal, (box.Reveal ? "Hide " : "Show ") + label.ToLowerInvariant());
        };
        var row = new DockPanel { Children = { reveal, box } };
        DockPanel.SetDock(reveal, Dock.Right);
        return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = label, Classes = { "strong" } }, row } };
    }

    public string Prompt { get; }

    /// <summary>The variant after a wrong password.</summary>
    internal bool Retry { get; }

    /// <summary>The password after OK; null after Cancel.</summary>
    public string? Password { get; private set; }

    /// <summary>The boxes (tests).</summary>
    internal SecretBox PasswordBox => _box;
    internal SecretBox? ConfirmBox => _confirmBox;

    /// <summary>The Caps Lock line is showing.</summary>
    internal bool CapsLockShown => _caps.IsVisible;

    /// <summary>The strength bar's segments and words (tests).</summary>
    internal Grid? StrengthBar => _strengthBar;
    internal string? StrengthWords => _strengthWords?.Text;

    /// <summary>The problem shown after OK (empty, mismatch, invisible characters), or null.</summary>
    internal string? Problem => _problem.IsVisible ? _problem.Text : null;

    private static bool CompatibleSelected() =>
        App.Instance?.Host is { Connected: true } h && h.Settings.Current.Security.Protection == PasswordProtection.Compatible;

    /// <summary>Re-reads Caps Lock: the line shows while it is on and one of the boxes has focus.</summary>
    internal void UpdateCaps()
    {
        bool show = CapsLock.IsOn && Boxes.Any(b => b.IsFocused);
        if (_caps.IsVisible != show) _caps.IsVisible = show;
    }

    private void UpdateStrength()
    {
        if (_strengthBar is null || _strengthWords is null) return;
        string text = _box.Text ?? "";
        var rating = PasswordStrength.Rate(text);
        int filled = text.Length == 0 ? 0 : rating.Segments;
        for (int i = 0; i < 3; i++)
        {
            _segmentBindings[i]?.Dispose();
            _segmentBindings[i] = _segments[i].Bind(Border.BackgroundProperty, this.GetResourceObservable(i < filled ? Tokens.Mark : Tokens.Sunk));
        }
        // The level in words; the bar only repeats it.
        _strengthWords.Text = text.Length == 0 ? "Strength: type a password to see how hard it is to guess." : rating.Words;
        AutomationProperties.SetName(_strengthBar, text.Length == 0 ? "Password strength: none yet" : rating.Spoken);
    }

    private void Accept()
    {
        string first = _box.Text ?? "";
        string? problem;
        string password;
        if (_isNew)
        {
            // A new password is checked as typed: invisible characters are refused, never silently removed.
            problem = PasswordText.ProblemOfNew(first, _confirmBox!.Text ?? "");
            password = first;
        }
        else
        {
            // One for an existing archive is used as typed (an older version may have set a password with a tab).
            password = Osmium.Desktop.TextInput.PasswordFromText(first, isNew: false);
            problem = password.Length == 0 ? PasswordText.Empty : null;
        }
        if (problem is not null)
        {
            _problem.Text = problem;
            _problem.IsVisible = true;
            if (_confirmBox is not null) _confirmBox.Clear();
            _box.SelectAll();
            _box.Focus(NavigationMethod.Tab);
            return;
        }
        Password = password;
        Close();
    }

    private void Cancel()
    {
        Password = null;
        Close();
    }

    /// <summary>Drops the text: the boxes are emptied and shown masked again.</summary>
    private void Clear()
    {
        foreach (var b in Boxes)
        {
            b.Reveal = false;
            b.Clear();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // AltGr arrives as Ctrl+Alt: AltGr+C types a character on many layouts and must never cancel or copy here.
        if (e.Key == Key.C && e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
        base.OnKeyDown(e);
    }

    /// <summary>Shows the dialog and returns the password, or null when cancelled (and under <see cref="Ui.Unattended"/>).</summary>
    public static Task<string?> AskAsync(string prompt, bool confirm) => AskAsync(prompt, confirm, retry: false);

    /// <summary><see cref="AskAsync(string, bool)"/> after a wrong password.</summary>
    internal static async Task<string?> AskAsync(string prompt, bool confirm, bool retry)
    {
        if (Ui.Unattended is not null) return null;
        var dialog = new PasswordDialog(prompt, confirm, retry);
        await dialog.ShowModalAsync();
        string? password = dialog.Password;
        dialog.Password = null;
        return password;
    }
}
