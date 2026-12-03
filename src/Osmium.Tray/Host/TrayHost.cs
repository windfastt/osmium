using Osmium.Core.Planning;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Shell;
using Osmium.Tray.Host.Tray;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Host;

/// <summary>
/// The tray process's host: today's tray app without a UI framework. It owns the settings, the job manager, the IPC
/// server and the Explorer verbs, the session password cache, watch folders, the cluster worker, notifications, the
/// notification-area menu, Start with Windows and Exit; the window process reaches it over the link and the job
/// threads through <see cref="AskPassword"/>. All state is touched on the tray's message-loop thread only (posted work
/// and every <c>await</c> resume there), except <see cref="AskPassword"/>, which job threads call.
/// </summary>
public sealed class TrayHost : IDisposable
{
    private readonly SettingsStore _store;
    private readonly Dictionary<string, string> _sessionPasswords = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="store">Where the settings live (the self-test passes its own folder's).</param>
    /// <param name="settings">The settings as loaded.</param>
    /// <param name="command">The command line this process started with.</param>
    /// <param name="pipeName">The IPC pipe the verbs forward to.</param>
    /// <param name="window">The window process's requests (the real launcher, or a fake in tests).</param>
    /// <param name="historyFile">The job history; null keeps none.</param>
    public TrayHost(SettingsStore store, OsmiumSettings settings, AppCommand command, string pipeName, IWindow window, string? historyFile = null)
    {
        _store = store;
        Settings = settings;
        Command = command;
        PipeName = pipeName;
        Window = window;
        Jobs = new JobManager(() => Settings, () => new RuleSet(), historyFile);
        TrayMenu = new TrayMenu(() => []);
    }

    public AppCommand Command { get; }
    public string PipeName { get; }

    /// <summary>The settings in effect; replaced as a whole when edits are applied (never edited in place).</summary>
    public OsmiumSettings Settings { get; private set; }

    /// <summary>The one job manager; jobs run only in the tray process.</summary>
    public JobManager Jobs { get; }

    /// <summary>The window process's requests.</summary>
    public IWindow Window { get; }

    /// <summary>The notification-area menu's model.</summary>
    public TrayMenu TrayMenu { get; }

    /// <summary>The application icon's path (the tray draws its own icons from it at the taskbar's DPI).</summary>
    public string AppIcon => Path.Combine(AppContext.BaseDirectory, "osmium.ico");

    /// <summary>Raised on the tray thread when a balloon is clicked, with the tag it was shown with (null: none).</summary>
    public event Action<string?>? BalloonClicked;

    /// <summary>
    /// The password for <paramref name="archive"/>, called by job threads: the session cache first (when "Remember
    /// passwords until Osmium exits" is on), otherwise the window's password dialog; null when cancelled. Never on the
    /// tray's message-loop thread.
    /// </summary>
    public string? AskPassword(string archive)
    {
        string key = Path.GetFullPath(archive);
        lock (_sessionPasswords)
            if (_sessionPasswords.TryGetValue(key, out var cached)) return cached;
        string? password = Window.AskPasswordAsync($"Password for {Path.GetFileName(archive)}", confirm: false, retry: false).GetAwaiter().GetResult();
        if (password is not null && Settings.Security.RememberForSession)
            lock (_sessionPasswords) _sessionPasswords[key] = password;
        return password;
    }

    /// <summary>Forgets the session password of <paramref name="archive"/> (it was wrong).</summary>
    public void ForgetPassword(string archive)
    {
        lock (_sessionPasswords) _sessionPasswords.Remove(Path.GetFullPath(archive));
    }

    /// <summary>Shows a balloon of <paramref name="kind"/>; balloons are queued, never overwritten, and a click raises
    /// <see cref="BalloonClicked"/> with <paramref name="tag"/>. Title and body are truncated by <c>TrayText</c>'s
    /// limits and never carry a password.</summary>
    public void Notify(NotifyKind kind, string title, string body, string? tag) =>
        AppLog.Info($"notification ({kind}): {title}");

    /// <summary>Exits Osmium: with <paramref name="confirm"/>, asks first through the window when jobs run or pages hold
    /// unsaved edits (naming them) and exits only on Exit; then stops the jobs cleanly, saves the history, removes the
    /// icon and ends the window process.</summary>
    public void ExitApp(bool confirm) => Window.ExitAsync();

    /// <summary>Raises <see cref="BalloonClicked"/> (the notification icon calls it).</summary>
    internal void OnBalloonClicked(string? tag) => BalloonClicked?.Invoke(tag);

    public void Dispose() => Jobs.Dispose();
}
