namespace Osmium.Tray.Host;

/// <summary>
/// The tray process's one thread: its Win32 message loop. Work posted from other threads (job events, IPC messages,
/// the link, worker failures) runs on it in the order posted, every <c>await</c> in the host resumes on it through
/// <see cref="Context"/>, and its timers tick on it. Tests use <see cref="ManualTrayLoop"/>, which runs everything on
/// the test's thread with a clock of its own.
/// </summary>
public interface ITrayLoop
{
    /// <summary>The synchronisation context of the loop's thread (installed on it before anything else).</summary>
    SynchronizationContext Context { get; }

    /// <summary>Whether the caller runs on the loop's thread.</summary>
    bool IsLoopThread { get; }

    /// <summary>The loop's clock (UTC).</summary>
    DateTime Now { get; }

    /// <summary>Runs <paramref name="action"/> on the loop's thread after the work already posted.</summary>
    void Post(Action action);

    /// <summary>Calls <paramref name="tick"/> on the loop's thread every <paramref name="interval"/> until disposed.</summary>
    IDisposable Every(TimeSpan interval, Action tick);

    /// <summary>Calls <paramref name="action"/> once on the loop's thread after <paramref name="delay"/>, unless disposed first.</summary>
    IDisposable After(TimeSpan delay, Action action);

    /// <summary>Ends the message loop (the process then exits).</summary>
    void Quit();
}
