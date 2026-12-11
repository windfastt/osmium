using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Threading;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Ui.Host.Requests;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Host;

/// <summary>
/// The window process's half of the host: what pages and the self-test call instead of a job manager. It holds the
/// state the tray process sends (jobs, history, settings without the cluster key, staging records, watch folders, the
/// cluster's state, the status line and the log) and sends every request over the link; the window never reads those
/// files itself. The tray's own requests (questions, password prompts, pickers, pages) reach <see cref="Requests"/>.
/// Members are called on the UI thread; events are raised there.
/// </summary>
public sealed class HostLink
{
    private ILinkTransport? _transport;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<LinkMessage>> _pending = new();
    private long _nextId;
    private MainWindow? _main;

    internal List<JobSnapshot> JobList { get; } = [];
    internal List<JobSnapshot> HistoryList { get; } = [];
    internal OsmiumSettings SettingsValue { get; set; } = new();
    internal bool KeySet { get; set; }
    internal IReadOnlyList<string> SettingsWarnings { get; set; } = [];
    internal List<StagingItem> StagingList { get; } = [];
    internal List<WatchFolderState> WatchList { get; } = [];
    internal ClusterState ClusterValue { get; set; } = ClusterState.Off;
    internal List<LogEntry> LogList { get; } = [];
    internal long LogReceived { get; private set; }
    internal int LogConnection { get; private set; }

    /// <summary>The most log entries the window keeps; older ones are dropped as new ones arrive.</summary>
    internal const int LogKept = 5000;

    /// <summary>Adds <paramref name="entries"/> to <paramref name="list"/> and drops the oldest past <see cref="LogKept"/>.</summary>
    internal static void AppendLog(List<LogEntry> list, IReadOnlyList<LogEntry> entries)
    {
        if (entries.Count >= LogKept)
        {
            list.Clear();
            list.AddRange(entries.Skip(entries.Count - LogKept));
            return;
        }
        int over = list.Count + entries.Count - LogKept;
        if (over > 0) list.RemoveRange(0, over);
        list.AddRange(entries);
    }

    private HostLink(ILinkTransport? transport)
    {
        _transport = transport;
        Jobs = new JobsView(this);
        Settings = new SettingsView(this);
        Rules = new RulesView(this);
        Cluster = new ClusterView(this);
        Staging = new StagingView(this);
        WatchFolders = new WatchView(this);
        Log = new LogView(this);
        Requests = new WindowRequests(this);
    }

    /// <summary>A host with no tray process behind it (<see cref="Connected"/> false): empty state, and every request
    /// throws <see cref="HostUnavailableException"/>. Used by <c>--smoke-alone</c>, headless tests and while
    /// disconnected.</summary>
    public static HostLink Offline() => new(null);

    /// <summary>A host on a connected, checked link: starts reading the tray's messages.</summary>
    public static HostLink Connect(ILinkTransport transport, LinkMode mode = LinkMode.Normal)
    {
        var host = new HostLink(transport) { Connected = true, Mode = mode, _uiReady = true };
        _ = host.ReadLoopAsync(transport);
        return host;
    }

    /// <summary>
    /// A host on a link made before Avalonia runs (the window process links first, then builds the app). Nothing touches
    /// Avalonia's dispatcher until <see cref="UiReady"/>: creating it from the link's reader thread would make that thread
    /// the UI thread, and the app's setup on the main thread would then fail. Messages that arrive earlier wait, in order.
    /// </summary>
    public static HostLink ConnectBeforeUi(ILinkTransport transport, LinkMode mode = LinkMode.Normal)
    {
        var host = new HostLink(transport) { Connected = true, Mode = mode };
        _ = host.ReadLoopAsync(transport);
        return host;
    }

    private readonly object _uiLock = new();
    private readonly List<Action> _early = [];
    private bool _uiReady;

    /// <summary>Work that arrived before <see cref="UiReady"/> and waits for the UI thread.</summary>
    internal int Waiting { get { lock (_uiLock) return _early.Count; } }

    /// <summary>The UI thread runs (call on it, once Avalonia is set up): what waited is handled first, in order.</summary>
    public void UiReady()
    {
        lock (_uiLock)
        {
            foreach (var a in _early) Dispatcher.UIThread.Post(a);
            _early.Clear();
            _uiReady = true;
        }
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread, or keeps it until there is one.</summary>
    private void ToUi(Action action)
    {
        lock (_uiLock)
        {
            if (!_uiReady) { _early.Add(action); return; }
        }
        Dispatcher.UIThread.Post(action);
    }

    /// <summary>The tray's mode from the handshake: the window honours its self-test switches only in self-test mode.</summary>
    public LinkMode Mode { get; private set; }

    /// <summary>Links again after the tray process stopped (a new tray process answered): the state it sends replaces
    /// what was held, unsaved edits in the pages stay, and the shell's banner goes.</summary>
    public void Reconnect(ILinkTransport transport)
    {
        _transport = transport;
        _pending.Clear();
        Connected = true;
        _ = ReadLoopAsync(transport);
        ConnectionChanged?.Invoke();
    }

    /// <summary>What holds the window process (set by <see cref="WindowHost"/>): an open main window holds it.</summary>
    internal LingerClock? Linger { get; set; }

    /// <summary>Raised on the UI thread when the window process should end (the tray asked, or the main window closed
    /// while the tray process is gone).</summary>
    public event Action? ExitRequested;

    internal void RequestExit() => ExitRequested?.Invoke();

    /// <summary>Forwards log lines to the tray's log.</summary>
    internal Task SendWindowLogAsync(IReadOnlyList<LogEntry> entries) =>
        Connected ? SendAsync(new WindowLog(entries)) : Task.CompletedTask;

    /// <summary>Keeps what this process put on the clipboard (copied files or text) after it exits, also when no window
    /// is open any more: the copy may have come from a dialog that has closed since.</summary>
    internal async Task FlushClipboardAsync()
    {
        if (_main is { IsVisible: true } w && TopLevel.GetTopLevel(w)?.Clipboard is { } clipboard) { await clipboard.FlushAsync(); return; }
        if (OperatingSystem.IsWindows())
        {
            int hr = ClipboardFlush.Flush();
            if (hr < 0) Desktop.Link.AppLog.Info($"The clipboard could not be kept after exit (0x{hr:X8}).");
        }
    }

    public IJobsView Jobs { get; }
    public ISettingsView Settings { get; }
    public IRulesView Rules { get; }
    public IClusterView Cluster { get; }
    public IStagingView Staging { get; }
    public IWatchFoldersView WatchFolders { get; }
    public ILogView Log { get; }

    /// <summary>The tray's requests to this window process, handled one at a time in order.</summary>
    internal WindowRequests Requests { get; }

    /// <summary>The status line's segments as the tray sent them.</summary>
    public IReadOnlyList<string> Status { get; private set; } = ["Idle"];

    /// <summary>Whether the tray process is connected. While false, pages disable what needs it and say why.</summary>
    public bool Connected { get; private set; }

    /// <summary>The link to a tray process existed and broke: the shell shows the disconnected banner. (An offline host,
    /// used by <c>--smoke-alone</c> and tests, is not disconnected.)</summary>
    public bool Disconnected => _transport is not null && !Connected;

    /// <summary>Raised on the UI thread when <see cref="Connected"/> changes.</summary>
    public event Action? ConnectionChanged;

    /// <summary>The main window if one is open (null otherwise).</summary>
    public MainWindow? Main => _main is { IsVisible: true } ? _main : null;

    /// <summary>The main window, created (not shown) when none is open.</summary>
    public MainWindow EnsureMain()
    {
        if (_main is { IsVisible: true }) return _main;
        var w = new MainWindow(this);
        IDisposable? hold = null;
        w.Opened += (_, _) => hold = Linger?.Hold("window");
        w.Closed += (_, _) =>
        {
            hold?.Dispose();
            if (ReferenceEquals(_main, w)) _main = null;
            if (Disconnected) RequestExit(); // closing the window while the tray process is gone ends this process
        };
        return _main = w;
    }

    /// <summary>Shows the main window on <paramref name="page"/> and brings it to the front.</summary>
    public void ShowMain(string page)
    {
        bool fresh = _main is not { IsVisible: true };
        var asked = System.Diagnostics.Stopwatch.StartNew();
        var main = EnsureMain();
        main.Navigate(page);
        if (fresh)
        {
            // The time to the first frame: from the process's start for its first window (a cold open), from the request
            // for a window built again inside the linger time (a reopen).
            bool first = _windowsShown++ == 0;
            main.Opened += (_, _) => main.RequestAnimationFrame(_ =>
            {
                long ms = first ? (long)(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds : asked.ElapsedMilliseconds;
                AppLog.Info(first ? $"Main window: first frame {ms} ms after the window process started"
                    : $"Main window: first frame {ms} ms after the request (reopened in the same process)");
            });
        }
        main.Show();
        Foreground.Bring(main);
    }

    private int _windowsShown;

    private readonly List<string> _operations = [];

    /// <summary>
    /// The window's own operation <paramref name="name"/> runs ("Lab run", "Recover files") until the returned object is
    /// disposed: Exit names it, and the window process does not linger out while it runs. UI thread.
    /// </summary>
    public IDisposable BeginOperation(string name)
    {
        _operations.Add(name);
        var hold = Linger?.Hold("operation");
        return new Operation(this, name, hold);
    }

    /// <summary>The window's operations that run now.</summary>
    public IReadOnlyList<string> RunningOperations => _operations.ToList();

    private sealed class Operation(HostLink host, string name, IDisposable? hold) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            host._operations.Remove(name);
            hold?.Dispose();
        }
    }

    private Dialogs.AboutDialog? _about;

    /// <summary>About Osmium (the tray menu, the Settings page); one at a time, over the main window when it is open.</summary>
    public void ShowAbout()
    {
        if (_about is { IsVisible: true } open) { Foreground.Bring(open); return; }
        _about = new Dialogs.AboutDialog(this);
        _about.Closed += (_, _) => _about = null;
        _ = _about.ShowModalAsync();
    }

    /// <summary>The application icon (the same file as the executables').</summary>
    public WindowIcon AppIcon => _appIcon ??= LoadIcon();

    // Loaded when a window first needs it: the asset loader exists only once Avalonia runs, and the link is made before.
    private WindowIcon? _appIcon;

    private static WindowIcon LoadIcon()
    {
        using var s = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Osmium.Window/Assets/osmium.ico"));
        return new WindowIcon(s);
    }

    /// <summary>
    /// The password for <paramref name="archive"/>: the tray's session cache first, otherwise the password dialog in
    /// this process; handed to the cache when "Remember passwords until Osmium exits" is on. Null when cancelled.
    /// </summary>
    public async Task<string?> AskPassword(string archive)
    {
        if (Connected && await RequestAsync(new CachedPasswordRequest(archive)) is CachedPasswordReply { Password: { } cached })
            return cached;
        string? password = await Passwords.PasswordDialog.AskAsync($"Password for {Path.GetFileName(archive)}", confirm: false);
        if (password is not null && Connected && SettingsValue.Security.RememberForSession)
            await SendAsync(new RememberPassword(archive, password));
        return password;
    }

    /// <summary>Forgets the session password of <paramref name="archive"/> (it was wrong).</summary>
    public void ForgetPassword(string archive) => _ = SendIfConnectedAsync(new ForgetPassword(archive));

    /// <summary>Asks the tray process to show a balloon; the click opens what <paramref name="tag"/> names.</summary>
    public void Notify(NotifyKind kind, string title, string body, string? tag) => _ = SendIfConnectedAsync(new NotifyRequest(kind, title, body, tag));

    /// <summary>Chooses the Lab's encoders before its first run, as the tray process chose the jobs' (set by the window
    /// process at start; null in tests and on an offline host keeps the process's default).</summary>
    public WindowEncoders? Encoders { get; set; }

    /// <summary>The engine fingerprint (computed by the tray process when first asked).</summary>
    public async Task<string> EngineFingerprintAsync()
    {
        try
        {
            if (Connected && await RequestAsync(new FingerprintRequest()) is TextReply r) return r.Text;
        }
        catch (Exception e) when (e is HostUnavailableException or IOException or ObjectDisposedException) { } // the tray went while asked
        return Desktop.AboutInfo.EngineFingerprint();
    }

    /// <summary>Asks the tray process to exit Osmium; with <paramref name="confirm"/> it asks first, naming the pages
    /// with unsaved changes.</summary>
    public void ExitApp(bool confirm) => _ = SendIfConnectedAsync(new ExitAppRequest(confirm));

    // ------------------------------------------------------------------ the link

    internal async Task<LinkMessage> RequestAsync(LinkMessage message)
    {
        if (!Connected || _transport is null) throw new HostUnavailableException();
        long id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<LinkMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        await _transport.SendAsync(message with { Id = id });
        return await tcs.Task;
    }

    internal async Task SendAsync(LinkMessage message)
    {
        if (!Connected || _transport is null) throw new HostUnavailableException();
        await _transport.SendAsync(message with { Id = Interlocked.Increment(ref _nextId) });
    }

    private async Task SendIfConnectedAsync(LinkMessage message)
    {
        if (Connected) await SendAsync(message);
    }

    /// <summary>Answers a request of the tray's.</summary>
    internal Task ReplyAsync(LinkMessage request, LinkMessage reply) =>
        _transport is null ? Task.CompletedTask : _transport.SendAsync(reply with { Id = Interlocked.Increment(ref _nextId), ReplyTo = request.Id });

    private async Task ReadLoopAsync(ILinkTransport transport)
    {
        try
        {
            while (await transport.ReceiveAsync() is { } m)
            {
                if (m.ReplyTo is { } to && _pending.TryRemove(to, out var tcs)) { tcs.TrySetResult(m); continue; }
                ToUi(() => Apply(m));
            }
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidDataException)
        {
            AppLog.Warn("The link to the tray process closed: " + e.Message);
        }
        ToUi(() =>
        {
            if (!ReferenceEquals(transport, _transport)) return; // an older link that was replaced
            Connected = false;
            foreach (var p in _pending.Values) p.TrySetException(new HostUnavailableException());
            ConnectionChanged?.Invoke();
        });
    }

    private void Apply(LinkMessage m)
    {
        switch (m)
        {
            case JobsPage p: if (p.Page == 0) JobList.Clear(); JobList.AddRange(p.Jobs); RaiseJobs(); break;
            case HistoryPage p: if (p.Page == 0) HistoryList.Clear(); HistoryList.AddRange(p.Jobs); RaiseJobs(); break;
            case JobChanged c:
                int i = JobList.FindIndex(j => j.Id == c.Job.Id);
                if (i >= 0) JobList[i] = c.Job; else JobList.Add(c.Job);
                RaiseJobs();
                break;
            case JobProgress g:
                int k = JobList.FindIndex(j => j.Id == g.Job);
                if (k >= 0)
                    JobList[k] = JobList[k] with { Phase = g.Phase, Fraction = g.Fraction, BytesIn = g.BytesIn, BytesOut = g.BytesOut,
                        BytesTotal = g.BytesTotal, Elapsed = g.Elapsed, Eta = g.Eta, Detail = g.Detail };
                RaiseJobs();
                break;
            case SettingsState s: SettingsValue = s.Settings; KeySet = s.ClusterKeySet; SettingsWarnings = s.Warnings; ((SettingsView)Settings).Raise(); break;
            case StagingPage p: if (p.Page == 0) StagingList.Clear(); StagingList.AddRange(p.Items); ((StagingView)Staging).Raise(); break;
            case WatchFoldersPage p: if (p.Page == 0) WatchList.Clear(); WatchList.AddRange(p.Folders); ((WatchView)WatchFolders).Raise(); break;
            case ClusterStateMessage c: ClusterValue = c.State; ((ClusterView)Cluster).Raise(); break;
            case StatusLine s: Status = s.Segments; break;
            case LogPage p:
                if (p.Page == 0)
                {
                    LogList.Clear();
                    LogReceived = 0;
                    LogConnection++;
                }
                AppendLog(LogList, p.Entries);
                LogReceived += p.Entries.Count;
                ((LogView)Log).Raise();
                break;
            case RulesChanged: ((RulesView)Rules).Raise(); break;
            case LogAppended a: AppendLog(LogList, a.Entries); LogReceived += a.Entries.Count; ((LogView)Log).Raise(); break;
            default: Requests.Enqueue(m); break;
        }
    }

    private void RaiseJobs() => ((JobsView)Jobs).Raise();

    // ------------------------------------------------------------------ the views

    private sealed class JobsView(HostLink h) : IJobsView
    {
        public IReadOnlyList<JobSnapshot> Snapshots => h.JobList;
        public IReadOnlyList<JobSnapshot> History => h.HistoryList;
        public event Action? Changed;
        internal void Raise() => Changed?.Invoke();
        public async Task<Guid> EnqueueAsync(JobRequest request) =>
            await h.RequestAsync(new EnqueueJob(request)) is EnqueueReply r ? r.Job : throw new HostUnavailableException();
        public void Pause(Guid id) => Control(JobAction.Pause, id);
        public void Resume(Guid id) => Control(JobAction.Resume, id);
        public void Cancel(Guid id) => Control(JobAction.Cancel, id);
        public void PauseAll() => Control(JobAction.PauseAll, null);
        public void ResumeAll() => Control(JobAction.ResumeAll, null);
        public void ClearFinished() => Control(JobAction.ClearFinished, null);
        private void Control(JobAction action, Guid? id) => _ = h.SendIfConnectedAsync(new ControlJob(action, id));

        public async Task<IReadOnlyList<string>> LogAsync(Guid id)
        {
            var lines = new List<string>();
            for (int page = 0; ; page++)
            {
                if (await h.RequestAsync(new JobLogRequest(id, page)) is not JobLogReply r) break;
                lines.AddRange(r.Lines);
                if (r.Last) break;
            }
            return lines;
        }
    }

    private sealed class SettingsView(HostLink h) : ISettingsView
    {
        public OsmiumSettings Current => h.SettingsValue.Clone();
        public bool ClusterKeySet => h.KeySet;
        public IReadOnlyList<string> Warnings => h.SettingsWarnings;
        public event Action? Changed;
        internal void Raise() => Changed?.Invoke();
        public async Task<ApplySettingsReply> ApplyAsync(SettingsChange change) =>
            await h.RequestAsync(new ApplySettings(change)) as ApplySettingsReply ?? new ApplySettingsReply(false, ["Osmium did not answer."]);
        public async Task<string?> RepairExplorerAsync() =>
            await h.RequestAsync(new RepairExplorer()) is Failed f ? f.Reason : null;
    }

    private sealed class RulesView(HostLink h) : IRulesView
    {
        public async Task<string> LoadAsync() => await h.RequestAsync(new LoadRules()) switch
        {
            RulesText t => t.Json,
            Failed f => throw new HostRefusedException(f.Reason),
            _ => new Core.Planning.RuleSet().ToJson(),
        };
        public event Action? Changed;
        internal void Raise() => Changed?.Invoke();
        public async Task<string?> SaveAsync(string json) => await h.RequestAsync(new SaveRules(json)) is Failed f ? f.Reason : null;
    }

    private sealed class ClusterView(HostLink h) : IClusterView
    {
        public ClusterState State => h.ClusterValue;
        public event Action? Changed;
        internal void Raise() => Changed?.Invoke();
        public async Task SaveKeyAsync(string key)
        {
            if (await h.RequestAsync(new SaveClusterKey(key)) is Failed f) throw new HostRefusedException(f.Reason);
        }
        public async Task<string> RevealKeyAsync() => await h.RequestAsync(new RevealClusterKey()) is ClusterKeyReply r ? r.Key : "";
        public async Task<IReadOnlyList<string>> FindWorkersAsync() => await h.RequestAsync(new FindWorkers()) is NamesReply r ? r.Names : [];
    }

    private sealed class StagingView(HostLink h) : IStagingView
    {
        public IReadOnlyList<StagingItem> Pending => h.StagingList;
        public event Action? Changed;
        internal void Raise() => Changed?.Invoke();
        public async Task FinishAsync(string id) => await h.RequestAsync(new StagingDecision(id, true));
        public async Task LeaveAsync(string id) => await h.RequestAsync(new StagingDecision(id, false));
    }

    private sealed class WatchView(HostLink h) : IWatchFoldersView
    {
        public WatchFolderState? StateOf(string folder) => h.WatchList.FirstOrDefault(w => string.Equals(w.Folder, folder, StringComparison.OrdinalIgnoreCase));
        public event Action? Changed;
        internal void Raise() => Changed?.Invoke();
    }

    private sealed class LogView(HostLink h) : ILogView
    {
        public IReadOnlyList<LogEntry> Entries => h.LogList;
        public long Received => h.LogReceived;
        public int Connection => h.LogConnection;
        public event Action? Changed;
        internal void Raise() => Changed?.Invoke();
    }
}
