using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Dialogs;

/// <summary>
/// The base of every Osmium dialog: Page background, a content area (<see cref="Body"/>) and a bottom button bar (a
/// LineSoft rule above it, the primary button on the right). Enter presses the default button, Esc the cancel button.
/// Its owner is the active Osmium window; with none (the tray asked while no window is open) it is centred on the
/// screen of the cursor and topmost. Every subclass carries <see cref="Controls.LayoutStrictAttribute"/>. UI thread only.
/// </summary>
public class ThemedDialog : Window
{
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly ContentControl _body = new();

    public ThemedDialog()
    {
        SizeToContent = SizeToContent.WidthAndHeight;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var bar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 12),
            Child = _buttons,
        };
        bar.Bind(Border.BorderBrushProperty, this.GetResourceObservable(Tokens.LineSoft));
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        _body.Margin = new Thickness(24, 20, 24, 16);
        root.Children.Add(_body);
        Content = root;
    }

    /// <summary>The dialog's content above the button bar.</summary>
    public object? Body
    {
        get => _body.Content;
        set => _body.Content = value;
    }

    /// <summary>Adds a button to the bar, left to right (the primary one last). <paramref name="isDefault"/>: Enter
    /// presses it and it carries the default mark; <paramref name="isCancel"/>: Esc presses it.</summary>
    public Button AddButton(string text, Action click, bool isDefault = false, bool isCancel = false, bool primary = false)
    {
        var b = new Button { Content = text, IsDefault = isDefault, IsCancel = isCancel, MinWidth = 88 };
        if (primary) b.Classes.Add("primary");
        b.Click += (_, _) => click();
        _buttons.Children.Add(b);
        return b;
    }

    /// <summary>The buttons of the bar, left to right.</summary>
    public IReadOnlyList<Button> Buttons => _buttons.Children.OfType<Button>().ToList();

    /// <summary>The active Osmium window, or null when none is open (tray-only moments).</summary>
    public static Window? ActiveOwner() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d
            ? d.Windows.FirstOrDefault(w => w.IsActive && w.IsVisible) ?? d.Windows.FirstOrDefault(w => w.IsVisible && w is not ThemedDialog)
            : null;

    /// <summary>Shows the dialog modally over the active Osmium window, or on its own (topmost, centred on the
    /// cursor's screen) when none is open; completes when it closes.</summary>
    public Task ShowModalAsync()
    {
        var owner = ActiveOwner();
        if (owner is not null) return ShowDialog(owner);
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var closed = new TaskCompletionSource();
        Closed += (_, _) => closed.TrySetResult();
        Show();
        Host.Foreground.Bring(this);
        return closed.Task;
    }

    /// <summary>A text block for names and paths (UserText), wrapping.</summary>
    protected static TextBlock UserText(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "user" } };
}
