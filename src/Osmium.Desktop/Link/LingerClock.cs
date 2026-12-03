namespace Osmium.Desktop.Link;

/// <summary>
/// When the window process may ask to exit. It stays for <see cref="LinkProtocol.Linger"/> after its last window or
/// dialog closed (a reopen inside that time is instant), restarting at each close, and never runs out while something
/// holds it: a window or dialog open, a question from the tray pending, a drag in progress or one of the window's own
/// operations running. It ends at once when the tray asks (Exit, <c>--quit</c>), when the link breaks while no window is
/// open, when the Windows session ends and on low memory while nothing holds it. Thread-safe.
/// </summary>
public sealed class LingerClock(TimeSpan linger, Func<DateTime> now)
{
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _holds = new(StringComparer.Ordinal);
    private DateTime _idleSince = now();
    private bool _endNow;

    public LingerClock() : this(LinkProtocol.Linger, () => DateTime.UtcNow) { }

    /// <summary>What holds the window process now ("window", "dialog", "question", "drag", "operation"), with counts.</summary>
    public IReadOnlyDictionary<string, int> Holds { get { lock (_lock) return new Dictionary<string, int>(_holds); } }

    /// <summary>Whether anything holds the process.</summary>
    public bool Held { get { lock (_lock) return _holds.Count > 0; } }

    /// <summary>Holds the process until the returned object is disposed; the linger restarts then.</summary>
    public IDisposable Hold(string what)
    {
        lock (_lock) _holds[what] = _holds.GetValueOrDefault(what) + 1;
        return new Release(this, what);
    }

    /// <summary>Ends the linger at once (the tray asked, the session ends, the link broke or memory is low): due as
    /// soon as nothing holds the process. With <paramref name="evenIfHeld"/> (Exit, <c>--quit</c>, the end of the
    /// session) it is due even while something holds it.</summary>
    public void EndNow(bool evenIfHeld = false)
    {
        lock (_lock)
        {
            _endNow = true;
            if (evenIfHeld) _holds.Clear();
        }
    }

    /// <summary>Whether the window process should now ask the tray "may I exit?".</summary>
    public bool Due
    {
        get
        {
            lock (_lock) return _holds.Count == 0 && (_endNow || now() - _idleSince >= linger);
        }
    }

    /// <summary>The tray said no (a request was in flight): the linger starts again.</summary>
    public void Restart() { lock (_lock) { _idleSince = now(); _endNow = false; } }

    private void Let(string what)
    {
        lock (_lock)
        {
            if (!_holds.TryGetValue(what, out int n)) return;
            if (n <= 1) _holds.Remove(what); else _holds[what] = n - 1;
            if (_holds.Count == 0) _idleSince = now();
        }
    }

    private sealed class Release(LingerClock clock, string what) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) clock.Let(what); }
    }
}
