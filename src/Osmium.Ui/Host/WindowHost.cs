using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;

namespace Osmium.Ui.Host;

/// <summary>
/// The window process's life on its UI thread: the linger (it stays <see cref="LinkProtocol.Linger"/> after its last
/// window or dialog closed, then asks the tray "may I exit?" and exits only on yes), its log lines forwarded to the
/// tray's log (kept in memory while the link is down, written to <c>window.log</c> only if it exits without a link), the
/// reconnect after the tray process stopped, and the exit itself (operations cancelled, the clipboard flushed, the last
/// log lines sent).
/// </summary>
public sealed partial class WindowHost
{
    /// <summary>How often the linger is checked and the log lines are sent.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    /// <summary>How often a disconnected window looks for a tray process again.</summary>
    public static readonly TimeSpan ReconnectEvery = TimeSpan.FromSeconds(2);

    private readonly HostLink _host;
    private readonly Func<Task<LinkConnection>>? _reconnect;
    private readonly Action<int> _shutdown;
    private readonly List<LogEntry> _unsent = [];
    private readonly object _logLock = new();
    private DispatcherTimer? _timer;
    private bool _asking, _reconnecting, _exiting;
    private DateTime _lastTry;

    /// <param name="host">The link to the tray process.</param>
    /// <param name="reconnect">Looks for a tray process again (null: never; tests).</param>
    /// <param name="shutdown">Ends the process with an exit code (the desktop lifetime's <c>Shutdown</c>).</param>
    /// <param name="linger">The linger's clock (tests pass their own).</param>
    public WindowHost(HostLink host, Func<Task<LinkConnection>>? reconnect, Action<int> shutdown, LingerClock? linger = null)
    {
        _host = host;
        _reconnect = reconnect;
        _shutdown = shutdown;
        Linger = linger ?? new LingerClock();
        host.Linger = Linger;
        host.ExitRequested += () => _ = ExitAsync(0);
        host.ConnectionChanged += OnConnectionChanged;
    }

    /// <summary>What holds the window process (windows, dialogs, questions, drags, operations).</summary>
    public LingerClock Linger { get; }

    /// <summary>Log lines waiting to be sent (at most <see cref="AppLog.Capacity"/>).</summary>
    public int Unsent { get { lock (_logLock) return _unsent.Count; } }

    /// <summary>Starts forwarding the log and checking the linger; call on the UI thread once Avalonia runs.</summary>
    public void Start()
    {
        foreach (var e in AppLog.Snapshot()) Keep(e); // what this process logged before (its start, the module check)
        AppLog.Sink = Keep;
        _timer = new DispatcherTimer(Tick, DispatcherPriority.Background, (_, _) => _ = OnTickAsync());
        _timer.Start();
    }

    /// <summary>Wires the desktop lifetime: the end of the Windows session ends the process as <c>--quit</c> does.</summary>
    public void Attach(IClassicDesktopStyleApplicationLifetime desktop) =>
        desktop.ShutdownRequested += (_, _) => { Linger.EndNow(evenIfHeld: true); FlushLog(); };

    private void Keep(LogEntry entry)
    {
        lock (_logLock)
        {
            _unsent.Add(entry);
            if (_unsent.Count > AppLog.Capacity) _unsent.RemoveRange(0, _unsent.Count - AppLog.Capacity);
        }
    }

    /// <summary>One tick: the log lines go out, a lost link is looked for again, and the linger is checked.</summary>
    internal async Task OnTickAsync()
    {
        FlushLog();
        if (_exiting) return;
        if (_host.Disconnected) { await TryReconnectAsync(); return; }
        if (LowMemory() && !Linger.Held) Linger.EndNow(); // Windows is low on memory: a lingering window goes now
        if (!_host.Connected || _asking || !Linger.Due) return;
        _asking = true;
        try
        {
            bool yes = await _host.RequestAsync(new MayExitRequest()) is MayExitReply { Yes: true };
            if (yes) await ExitAsync(0);
            else Linger.Restart();
        }
        catch (HostUnavailableException) { }
        finally { _asking = false; }
    }

    private nint _lowMemory = -1;

    /// <summary>Windows' low-memory notification (<c>CreateMemoryResourceNotification</c>).</summary>
    private bool LowMemory()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (_lowMemory == -1) _lowMemory = CreateMemoryResourceNotification(0 /* LowMemoryResourceNotification */);
        return _lowMemory != 0 && QueryMemoryResourceNotification(_lowMemory, out int low) && low != 0;
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    private static partial nint CreateMemoryResourceNotification(int type);

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool QueryMemoryResourceNotification(nint handle, out int low);

    /// <summary>Sends the log lines kept so far (in batches), when linked.</summary>
    public void FlushLog()
    {
        if (!_host.Connected) return;
        List<LogEntry> batch;
        lock (_logLock)
        {
            if (_unsent.Count == 0) return;
            batch = [.. _unsent];
            _unsent.Clear();
        }
        foreach (var page in LinkLimits.Pages(batch.Select(LinkLimits.Cap).ToList(), (items, _, _) => new LogPage(items)))
            _ = _host.SendWindowLogAsync(page.Entries);
    }

    private void OnConnectionChanged()
    {
        if (_host.Connected || _exiting) return;
        // The tray process stopped. With no window open the process ends at once; an open window shows the banner,
        // keeps its edits and looks for a tray process again.
        Linger.EndNow();
        if (!Linger.Held) _ = ExitAsync(0);
    }

    private async Task TryReconnectAsync()
    {
        if (_reconnect is null || _reconnecting || DateTime.UtcNow - _lastTry < ReconnectEvery) return;
        _reconnecting = true;
        _lastTry = DateTime.UtcNow;
        try
        {
            var c = await _reconnect();
            if (c is { Outcome: LinkOutcome.Connected, Transport: { } t })
            {
                _host.Reconnect(t);
                Linger.Restart();
                AppLog.Info("Osmium's window is linked again.");
            }
        }
        finally { _reconnecting = false; }
    }

    /// <summary>The window process ends: its operations are cancelled, the clipboard is flushed if it holds files, and its
    /// last log lines are sent (or written to <c>window.log</c> without a link).</summary>
    public async Task ExitAsync(int code)
    {
        if (_exiting) return;
        _exiting = true;
        _timer?.Stop();
        try { await _host.FlushClipboardAsync(); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        AppLog.Info("Osmium's window exits.");
        FlushLog();
        AppLog.Sink = null;
        if (!_host.Connected) WriteWindowLog();
        _shutdown(code);
    }

    /// <summary>The lines that could not be sent, beside the tray's log.</summary>
    private void WriteWindowLog()
    {
        List<LogEntry> lines;
        lock (_logLock) lines = [.. _unsent];
        if (lines.Count == 0) return;
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            File.AppendAllLines(Path.Combine(AppPaths.LogDir, "window.log"), lines.Select(AppLog.Format));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
