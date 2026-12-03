using Osmium.Desktop.Link;

namespace Osmium.Tray.Host.Tray;

/// <summary>A job's progress as the notification-area icon draws it: the ring's step (0 to 25), paused or failed.</summary>
public sealed record TrayProgress(int Bucket, bool Paused, bool Failed);

/// <summary>
/// The notification-area icon (<c>Shell_NotifyIconW</c> with <c>NOTIFYICON_VERSION_4</c> in the tray process;
/// <see cref="RecordingTrayIcon"/> in tests). Calls come on the tray thread. What happens on the icon (clicks, the menu
/// key, balloons shown, hidden or clicked) reaches the host as <see cref="ITrayEvents"/>.
/// </summary>
public interface ITrayIcon
{
    /// <summary>Adds the icon (<c>NIM_ADD</c>, then <c>NIM_SETVERSION</c>); false when Windows refused, retried at the
    /// next <c>TaskbarCreated</c>.</summary>
    bool Add();

    /// <summary>Removes the icon.</summary>
    void Remove();

    /// <summary>Sets the tooltip (at most <c>TrayText.TooltipMax</c> characters).</summary>
    void SetTooltip(string text);

    /// <summary>Shows a job's progress ring, or the application icon for null.</summary>
    void SetProgress(TrayProgress? progress);

    /// <summary>Sends a balloon now (<c>NIF_INFO</c>, quiet time respected); false when Windows refused. Only
    /// <see cref="BalloonQueue"/> calls it, one balloon at a time.</summary>
    bool ShowBalloon(NotifyKind kind, string title, string body);
}

/// <summary>An icon for tests: records each call as a line.</summary>
internal sealed class RecordingTrayIcon : ITrayIcon
{
    private readonly List<string> _calls = [];

    public IReadOnlyList<string> Calls { get { lock (_calls) return _calls.ToList(); } }

    /// <summary>The balloons sent, oldest first.</summary>
    public IReadOnlyList<(NotifyKind Kind, string Title, string Body)> Balloons { get { lock (_calls) return _balloons.ToList(); } }
    private readonly List<(NotifyKind, string, string)> _balloons = [];

    /// <summary>What <see cref="Add"/> answers (Windows refuses while Explorer restarts).</summary>
    public bool AddSucceeds { get; set; } = true;

    public string Tooltip { get; private set; } = "";
    public TrayProgress? Progress { get; private set; }
    public bool Visible { get; private set; }

    private void Record(string line) { lock (_calls) _calls.Add(line); }

    public bool Add() { Record("add"); Visible = AddSucceeds; return AddSucceeds; }
    public void Remove() { Record("remove"); Visible = false; }
    public void SetTooltip(string text) { Tooltip = text; }
    public void SetProgress(TrayProgress? progress) { Progress = progress; }

    public bool ShowBalloon(NotifyKind kind, string title, string body)
    {
        lock (_calls) _balloons.Add((kind, title, body));
        Record($"balloon: {title}");
        return true;
    }
}
