using Osmium.Desktop.Link;
using Osmium.Desktop.Tray;

namespace Osmium.Tray.Host.Tray;

/// <summary>
/// Balloons, one at a time. <c>Shell_NotifyIcon</c> carries no id per balloon and a newer one replaces the one on
/// screen, so balloons are queued, never overwritten: the next is sent after the current one's hide, timeout or click,
/// or after <see cref="Patience"/> without any of them. The tag of the balloon sent last is recorded when Windows reports
/// it shown, and a click maps to that tag only. Quiet time and Focus Assist can suppress a balloon while Windows reports
/// success, so nothing may be reachable only through one. Runs on the tray thread.
/// </summary>
internal sealed class BalloonQueue(ITrayIcon icon, ITrayLoop loop)
{
    /// <summary>How long the queue waits for a sent balloon's hide, timeout or click before it sends the next.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly Queue<(NotifyKind Kind, string Title, string Body, string? Tag)> _waiting = new();
    private (string? Tag, bool Sent)? _current;
    private string? _shownTag;
    private bool _shown;
    private IDisposable? _patience;

    /// <summary>Balloons waiting behind the one on screen.</summary>
    public int Waiting => _waiting.Count;

    /// <summary>Queues a balloon; title and body are cut to Windows' limits.</summary>
    public void Enqueue(NotifyKind kind, string title, string body, string? tag)
    {
        _waiting.Enqueue((kind, TrayText.Truncate(title, TrayText.BalloonTitleMax), TrayText.Truncate(body, TrayText.BalloonBodyMax), tag));
        if (_current is null) SendNext();
    }

    /// <summary><c>NIN_BALLOONSHOW</c>: the balloon sent last is on screen.</summary>
    public void Shown()
    {
        if (_current is not { } c) return;
        _shownTag = c.Tag;
        _shown = true;
    }

    /// <summary><c>NIN_BALLOONHIDE</c> or <c>NIN_BALLOONTIMEOUT</c>: the balloon left; the next one is sent.</summary>
    public void Gone()
    {
        _shown = false;
        SendNext();
    }

    /// <summary><c>NIN_BALLOONUSERCLICK</c>: the tag of the balloon shown last, with whether one was shown at all (a
    /// click without a recorded show opens the main window). The next balloon is sent.</summary>
    public (bool Known, string? Tag) Clicked()
    {
        var result = (_shown, _shownTag);
        _shown = false;
        _shownTag = null;
        SendNext();
        return result;
    }

    /// <summary>Drops every waiting balloon (the session ends).</summary>
    public void Clear()
    {
        _waiting.Clear();
        _patience?.Dispose();
        _current = null;
    }

    private void SendNext()
    {
        _patience?.Dispose();
        _patience = null;
        _current = null;
        while (_waiting.TryDequeue(out var b))
        {
            if (!icon.ShowBalloon(b.Kind, b.Title, b.Body)) continue; // refused: nothing will report on it
            _current = (b.Tag, true);
            _patience = loop.After(Patience, () => { _shown = false; SendNext(); });
            return;
        }
    }
}
