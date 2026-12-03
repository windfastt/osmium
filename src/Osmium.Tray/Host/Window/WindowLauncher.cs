using Osmium.Desktop.Link;

namespace Osmium.Tray.Host.Window;

/// <summary>The window process's state as the tray sees it.</summary>
public enum WindowState { NotRunning, Starting, Connected, Exiting }

/// <summary>
/// The tray's side of the window process (<see cref="IWindow"/>): it starts the window process when a request needs it
/// (never at its own start), queues requests in order while it starts, delivers them in order once linked, answers the
/// window's "may I exit?" (yes only with nothing in flight), watches the heartbeat, and applies the crash and
/// start-failure rules. One window process at a time; a second is told it is busy. Runs on the tray's thread, except
/// <see cref="AskFromWorker"/>, which job threads call.
/// </summary>
public sealed class WindowLauncher : IWindow, IDisposable
{
    /// <summary>At most this many requests wait while the window starts; beyond it a question gets its safe outcome
    /// and a further <c>show</c> is merged into the one queued.</summary>
    public const int MaxQueued = 256;

    /// <summary>After this many failed starts in a row the tray stops starting the window for questions (they get their
    /// safe outcome) until the user opens it.</summary>
    public const int FailuresBeforeHolding = 3;

    /// <summary>A started window that ends within this time counts as a failed start.</summary>
    public static readonly TimeSpan EarlyEnd = TimeSpan.FromSeconds(10);

    /// <summary>How long Exit and <c>--quit</c> wait for the window process before ending it.</summary>
    public static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);

    /// <summary>Balloon tags: the window closed unexpectedly (click: open it again); it does not respond (click: close it).</summary>
    public const string ClosedTag = "window-closed", HungTag = "window-hung";

    private readonly ITrayLoop _loop;
    private readonly IWindowStarter _starter;
    private readonly ILinkListener _listener;
    private readonly LinkMode _mode;
    private readonly List<QueuedRequest> _queue = [];
    private TrayHost? _host;
    private IWindowProcess? _process;
    private WindowSession? _session;
    private DateTime _startedAt;
    private IDisposable? _startTimer, _beatTimer, _exitTimer;
    private TaskCompletionSource? _gone;
    private int _failures;
    private bool _hung, _hungAnnounced, _userAsked, _disposed, _lostQuestion, _refused;

    public WindowLauncher(ITrayLoop loop, IWindowStarter starter, ILinkListener listener, LinkMode mode)
    {
        _loop = loop;
        _starter = starter;
        _listener = listener;
        _mode = mode;
    }

    public WindowState State { get; private set; }

    /// <summary>The window process's id while one runs (0 otherwise).</summary>
    public int ProcessId => _process?.Id ?? 0;

    /// <summary>Failed starts in a row.</summary>
    public int Failures => _failures;

    /// <summary>Requests waiting for the window to link.</summary>
    public int Queued => _queue.Count;

    /// <summary>Connects the launcher to its host and starts listening. Call once, on the tray thread.</summary>
    public void Attach(TrayHost host)
    {
        _host = host;
        _listener.Start(peer => _loop.Post(() => OnPeer(peer)));
    }

    // ------------------------------------------------------------------ IWindow

    public Task ShowAsync(string page, string? select = null)
    {
        _userAsked = true;
        return DeliverAsync(new ShowPage(page, select), showsSomething: true);
    }

    public Task OpenArchiveAsync(string path) => DeliverAsync(new OpenArchive(path), showsSomething: true);

    public async Task AddPathsAsync(IEnumerable<string> paths)
    {
        foreach (var chunk in LinkProtocol.PathChunks(paths)) await DeliverAsync(new AddPaths(chunk), showsSomething: true);
    }

    public async Task<bool> AskAsync(string text, string yes, string no, string title, bool yesIsDefault) =>
        await DeliverAsync(new AskQuestion(text, yes, no, title, yesIsDefault, null), showsSomething: true) is AskQuestionReply { Yes: true };

    public bool AskFromWorker(string text, string yes, string no, string title, bool yesIsDefault)
    {
        if (_loop.IsLoopThread) throw new InvalidOperationException("A job's question is asked from its own thread, never from the tray's thread.");
        Task<bool>? asked = null;
        _loop.Context.Send(_ => asked = AskAsync(text, yes, no, title, yesIsDefault), null);
        return asked!.GetAwaiter().GetResult();
    }

    public async Task<string?> AskPasswordAsync(string prompt, bool confirm, bool retry) =>
        await DeliverAsync(new AskPasswordRequest(prompt, confirm, retry, null), showsSomething: true) is PasswordAnswer a ? a.Password : null;

    public async Task<string?> PickSaveFileAsync(string title, string? suggestedName, IReadOnlyList<string> fileTypes) =>
        (await PickAsync(new PickRequest(PickKind.SaveFile, title, suggestedName, fileTypes, false, null))).FirstOrDefault();

    public async Task<string?> PickFolderAsync(string title) =>
        (await PickAsync(new PickRequest(PickKind.Folder, title, null, [], false, null))).FirstOrDefault();

    public Task<IReadOnlyList<string>> PickFilesAsync(string title, IReadOnlyList<string> fileTypes, bool multiple) =>
        PickAsync(new PickRequest(PickKind.Files, title, null, fileTypes, multiple, null));

    private async Task<IReadOnlyList<string>> PickAsync(PickRequest request) =>
        await DeliverAsync(request, showsSomething: true) is PickReply r ? r.Paths : [];

    public async Task<IReadOnlyList<string>> UnsavedPagesAsync() =>
        State == WindowState.Connected && _session is { } s && await s.RequestAsync(new UnsavedPagesRequest()) is NamesReply r ? r.Names : [];

    public async Task<IReadOnlyList<string>> RunningOperationsAsync() =>
        State == WindowState.Connected && _session is { } s && await s.RequestAsync(new RunningOperationsRequest()) is NamesReply r ? r.Names : [];

    /// <summary>Ends the window process: asks it to exit, waits up to <see cref="ExitWait"/>, then ends it. Requests
    /// queued meanwhile get their safe outcomes.</summary>
    public Task ExitAsync()
    {
        foreach (var q in _queue.ToList()) Complete(q, LinkProtocol.SafeOutcome(q.Request));
        _queue.Clear();
        if (_process is null) { State = WindowState.NotRunning; return Task.CompletedTask; }
        var gone = Gone();
        if (_hung || State == WindowState.Starting || _session is null)
        {
            State = WindowState.Exiting;
            _process.Terminate();
        }
        else if (State != WindowState.Exiting)
        {
            _session.Post(new ExitWindow());
            State = WindowState.Exiting;
        }
        _exitTimer ??= _loop.After(ExitWait, () =>
        {
            _exitTimer = null;
            if (_process is { } p) { AppLog.Warn("The window process did not exit in time and was ended."); p.Terminate(); }
        });
        return gone;
    }

    /// <summary>Blocks until the window process has ended or <paramref name="timeout"/> passed (the end of the session,
    /// where the tray's thread may wait); true when none runs any more.</summary>
    public bool WaitForExit(TimeSpan timeout)
    {
        try { return _process is not { } p || p.Exited.Wait(timeout); }
        catch (AggregateException) { return true; }
    }

    /// <summary>The window process stopped responding and the user chose to close it.</summary>
    public void CloseHung()
    {
        if (_process is null) return;
        AppLog.Warn("The window process was ended because it stopped responding.");
        State = WindowState.Exiting;
        _process.Terminate();
    }

    // ------------------------------------------------------------------ delivering

    private sealed record QueuedRequest(LinkMessage Request, bool ShowsSomething, TaskCompletionSource<LinkMessage?> Done);

    private Task<LinkMessage?> DeliverAsync(LinkMessage request, bool showsSomething)
    {
        bool question = LinkProtocol.IsQuestion(request);
        if (State == WindowState.Connected && _session is { } session)
        {
            if (question && _hung) return Task.FromResult(LinkProtocol.SafeOutcome(request));
            if (showsSomething) _starter.AllowForeground(session.ProcessId);
            return session.RequestAsync(request);
        }
        if (question && _failures >= FailuresBeforeHolding && !_userAsked)
        {
            AppLog.Warn($"A question was answered with its safe default: Osmium's window failed to start {_failures} times in a row.");
            return Task.FromResult(LinkProtocol.SafeOutcome(request));
        }
        if (_queue.Count >= MaxQueued)
        {
            if (request is ShowPage && _queue.FirstOrDefault(q => q.Request is ShowPage) is { } show) return show.Done.Task;
            AppLog.Warn("Too many requests wait for Osmium's window; one was answered with its safe default.");
            return Task.FromResult(LinkProtocol.SafeOutcome(request));
        }
        var queued = new QueuedRequest(request, showsSomething, new TaskCompletionSource<LinkMessage?>(TaskCreationOptions.RunContinuationsAsynchronously));
        _queue.Add(queued);
        if (State == WindowState.NotRunning) StartWindow();
        return queued.Done.Task;
    }

    private void Complete(QueuedRequest q, LinkMessage? reply) => q.Done.TrySetResult(reply);

    /// <summary>Starts the window process. The link's server already listens (it does from the tray's start).</summary>
    private void StartWindow()
    {
        if (_host is null) throw new InvalidOperationException("The launcher was not attached to its host.");
        bool userAsked = _userAsked;
        _userAsked = false;
        _hung = _hungAnnounced = false;
        var process = _starter.Start(_listener.Name, _mode);
        if (process is null)
        {
            Failed("could not be started", userAsked);
            return;
        }
        _process = process;
        _gone = null;
        _startedAt = _loop.Now;
        State = WindowState.Starting;
        AppLog.Info($"Osmium's window started (process {process.Id})");
        _ = WatchExitAsync(process);
        _startTimer = _loop.After(LinkProtocol.StartTimeout, () =>
        {
            _startTimer = null;
            if (State != WindowState.Starting || !ReferenceEquals(_process, process)) return;
            AppLog.Error($"Osmium's window did not link within {LinkProtocol.StartTimeout.TotalSeconds:0} s and was ended.");
            process.Terminate();
        });
    }

    private async Task WatchExitAsync(IWindowProcess process)
    {
        try { await process.Exited.ConfigureAwait(false); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _loop.Post(() => OnProcessGone(process));
    }

    private void Failed(string what, bool userAsked, bool retry = true)
    {
        _failures++;
        AppLog.Error($"Osmium's window {what} ({_failures} time(s) in a row).");
        foreach (var q in _queue.Where(q => LinkProtocol.IsQuestion(q.Request) || _failures >= FailuresBeforeHolding).ToList())
        {
            Complete(q, LinkProtocol.SafeOutcome(q.Request));
            _queue.Remove(q);
        }
        if (userAsked && _failures > FailuresBeforeHolding)
            _host?.ShowError($"Osmium's window could not be started. The log in {Desktop.Settings.AppPaths.LogDir} says why.");
        State = WindowState.NotRunning;
        // What is still queued (a show, paths from Explorer) gets one more try unless starts keep failing.
        if (retry && _queue.Count > 0 && _failures < FailuresBeforeHolding) StartWindow();
        else
        {
            foreach (var q in _queue) Complete(q, LinkProtocol.SafeOutcome(q.Request));
            _queue.Clear();
        }
    }

    // ------------------------------------------------------------------ the link

    private void OnPeer(LinkPeer peer)
    {
        if (_disposed || _host is null) { _ = peer.Transport.DisposeAsync(); return; }
        bool ours = _process is not null && peer.ProcessId == _process.Id && State == WindowState.Starting;
        bool adopt = _process is null && State == WindowState.NotRunning;
        if (!ours && !adopt)
        {
            AppLog.Info($"A second window process ({peer.ProcessId}) was told that one runs already.");
            _ = RefuseBusyAsync(peer.Transport);
            return;
        }
        if (adopt)
        {
            _process = _starter.Attach(peer.ProcessId);
            if (_process is null) { _ = peer.Transport.DisposeAsync(); return; }
            AppLog.Info($"Osmium's window (process {peer.ProcessId}) was taken over.");
            _gone = null;
            _startedAt = _loop.Now;
            State = WindowState.Starting;
            _ = WatchExitAsync(_process);
        }
        var session = new WindowSession(_host, this, _loop, peer, _mode);
        session.Welcomed += OnWelcomed;
        session.Closed += OnSessionClosed;
        _session = session;
        session.Start();
    }

    private static async Task RefuseBusyAsync(ILinkTransport transport)
    {
        try { await transport.SendAsync(new Busy()).ConfigureAwait(false); }
        catch (IOException) { }
        await transport.DisposeAsync().ConfigureAwait(false);
    }

    private void OnWelcomed(WindowSession session)
    {
        if (!ReferenceEquals(session, _session)) return;
        _startTimer?.Dispose();
        _startTimer = null;
        _failures = 0;
        State = WindowState.Connected;
        _beatTimer = _loop.Every(LinkProtocol.HeartbeatInterval, () => Beat(session));
        var queued = _queue.ToList();
        _queue.Clear();
        foreach (var q in queued)
        {
            if (q.ShowsSomething) _starter.AllowForeground(session.ProcessId);
            var reply = session.RequestAsync(q.Request);
            _ = reply.ContinueWith(t => Complete(q, t.Result), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private void Beat(WindowSession session)
    {
        if (!ReferenceEquals(session, _session) || State != WindowState.Connected) return;
        if (!_hung && session.QuestionPending && _loop.Now - session.LastBeat >= LinkProtocol.NotResponding)
        {
            // The window's UI thread no longer answers while a job waits for it: every pending request gets the
            // outcome of a crash, and the user can close the window.
            _hung = true;
            AppLog.Error("Osmium's window is not responding; its pending questions got their safe answers.");
            session.FailPending();
            if (!_hungAnnounced)
            {
                _hungAnnounced = true;
                _host?.Notify(NotifyKind.Warning, "Osmium's window is not responding.", "Click here to close it. Your jobs keep running.", HungTag);
            }
        }
        else if (_hung && _loop.Now - session.LastBeat < LinkProtocol.HeartbeatInterval * 2) _hung = false;
        session.Beat();
    }

    /// <summary>The window's "idle, may I exit?": yes only with nothing in flight; the window then exits and a request
    /// that arrives meanwhile waits for it to be gone and starts a new one.</summary>
    internal bool MayExit(WindowSession session)
    {
        if (!ReferenceEquals(session, _session) || State != WindowState.Connected) return false;
        if (_queue.Count > 0 || session.Busy) return false;
        State = WindowState.Exiting;
        AppLog.Info("Osmium's window is idle and exits.");
        return true;
    }

    /// <summary>The link closed. The process may still be ending: requests wait in the queue until it is gone
    /// (<see cref="OnProcessGone"/>), which then starts a new one for them.</summary>
    private void OnSessionClosed(WindowSession session)
    {
        if (!ReferenceEquals(session, _session)) return;
        _session = null;
        _lostQuestion |= session.QuestionPendingAtClose;
        _refused |= session.Refused;
        _beatTimer?.Dispose();
        _beatTimer = null;
    }

    private void OnProcessGone(IWindowProcess process)
    {
        if (!ReferenceEquals(process, _process)) { process.Dispose(); return; }
        var was = State;
        bool early = _loop.Now - _startedAt < EarlyEnd;
        _session?.Close();
        bool questionPending = _lostQuestion;
        _lostQuestion = false;
        _session = null;
        _beatTimer?.Dispose();
        _beatTimer = null;
        _startTimer?.Dispose();
        _startTimer = null;
        _exitTimer?.Dispose();
        _exitTimer = null;
        _process = null;
        process.Dispose();
        State = WindowState.NotRunning;
        var gone = _gone;
        _gone = null;
        gone?.TrySetResult();
        if (was == WindowState.Starting)
        {
            bool refused = _refused;
            _refused = false;
            // A refused window (other version or mode) is not started again for what waits: it would be refused again.
            Failed(refused ? "was refused" : "ended before it linked", userAsked: false, retry: !refused);
            return;
        }
        if (was == WindowState.Connected)
        {
            AppLog.Error("Osmium's window closed unexpectedly. Jobs keep running.");
            if (early) _failures++;
            if (questionPending || _hungAnnounced)
                _host?.Notify(NotifyKind.Warning, "Osmium's window closed unexpectedly.", "Your jobs keep running.", ClosedTag);
        }
        else AppLog.Info("Osmium's window exited.");
        _hung = false;
        // A request that arrived while the old process exited starts a new one now that it is gone.
        if (_queue.Count > 0) StartWindow();
    }

    private Task Gone() => (_gone ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener.Dispose();
        _session?.Close();
        _process?.Dispose();
    }
}
