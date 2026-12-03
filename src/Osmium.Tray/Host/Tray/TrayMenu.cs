namespace Osmium.Tray.Host.Tray;

/// <summary>One item of the notification-area menu: its text with an access key ("&amp;Open Osmium"), what it does,
/// whether it is enabled, checked or the default (drawn bold), and its submenu. A null <see cref="Text"/> is a
/// separator.</summary>
public sealed record TrayMenuItem(string? Text, Action? Invoke = null, bool Enabled = true, bool Checked = false,
    IReadOnlyList<TrayMenuItem>? Submenu = null, bool Default = false)
{
    public static TrayMenuItem Separator { get; } = new((string?)null);
}

/// <summary>
/// The notification-area menu's model, built as today's app builds its menu (recent jobs, profiles, open, pause, lend
/// this PC, exit…), so tests and the self-test see the same items in the same order. The native menu (a Win32 popup
/// menu that follows the system's light or dark app theme) is drawn from it each time it opens.
/// </summary>
public sealed class TrayMenu
{
    private readonly Func<IReadOnlyList<TrayMenuItem>> _build;

    public TrayMenu(Func<IReadOnlyList<TrayMenuItem>> build) => _build = build;

    /// <summary>The items as the menu would show them now (built fresh on every call, on the tray thread).</summary>
    public IReadOnlyList<TrayMenuItem> Items => _build();
}
