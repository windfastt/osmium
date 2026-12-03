using Osmium.Core.Container;
using Osmium.Core.Distributed;
using Osmium.Core.Planning;
using Osmium.Desktop.Ipc;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Shell;
using Osmium.Desktop.Tray;
using Osmium.Desktop.Watch;
using Osmium.Tray.Host.Tray;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Host;

/// <summary>What the tray host runs on: its thread, the notification-area icon and Windows' other services.</summary>
public sealed record TrayParts(ITrayLoop Loop, ITrayIcon Icon, ITrayPlatform Platform);

/// <summary>
/// The tray process's host: today's tray app without a UI framework. It owns the settings, the job manager, the IPC
/// server and the Explorer verbs, the session password cache, watch folders, the cluster worker, notifications, the
/// notification-area menu, Start with Windows and Exit; the window process reaches it over the link and the job
/// threads through <see cref="AskPassword"/>. All state is touched on the tray's thread only (posted work, timers and
/// every <c>await</c> resume there), except <see cref="AskPassword"/>, which job threads call.
/// </summary>
public sealed class TrayHost : ITrayEvents, IDisposable
{
    /// <summary>Tags of balloons: what a click opens.</summary>
    public const string JobTagPrefix = "job:", JobsTag = "jobs", ClusterTag = "cluster";

    private readonly SettingsStore _store;
    private readonly ITrayLoop _loop;
    private readonly ITrayIcon _icon;
    private readonly ITrayPlatform _platform;
    private readonly BalloonQueue _balloons;
    private readonly Dictionary<string, string> _sessionPasswords = new(StringComparer.OrdinalIgnoreCase);
    private readonly InvocationCoalescer _coalescer;
    private readonly WatchFolderEngine _watch;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly HashSet<string> _retryPassword = new(StringComparer.OrdinalIgnoreCase);
    private readonly StagingRecords _staging;
    private string? _watchKey;
    private IDisposable? _rewatch;
    private readonly List<JobSnapshot> _recentFinished = [];
    private readonly List<IDisposable> _timers = [];
    private readonly JobFeed _feed = new();
    private IpcServer? _ipc;
    private IDisposable? _aggregate;
    private CancellationTokenSource? _workerCts;
    private WorkerServer? _worker;
    private Task? _workerTask;
    private string? _workerWarning, _workerErrorNotified, _lastTickError, _lastTooltip;
    private TrayProgress? _lastProgress;
    private bool _exiting, _started, _iconAdded;
    private LogEntry? _lastLogSent;
    private IReadOnlyList<string> _lastStatus = [];

    /// <param name="store">Where the settings live (the self-test passes its own folder's).</param>
    /// <param name="settings">The settings as loaded.</param>
    /// <param name="command">The command line this process started with.</param>
    /// <param name="pipeName">The IPC pipe the verbs forward to; null serves none (tests).</param>
    /// <param name="parts">The tray thread, the icon and the platform.</param>
    /// <param name="window">Makes the window process's requests (the real launcher, or a fake in tests).</param>
    /// <param name="historyFile">The job history; null keeps none.</param>
    public TrayHost(SettingsStore store, OsmiumSettings settings, AppCommand command, string? pipeName, TrayParts parts,
        Func<TrayHost, IWindow> window, string? historyFile = null)
    {
        _store = store;
        Settings = settings;
        Command = command;
        PipeName = pipeName;
        _loop = parts.Loop;
        _icon = parts.Icon;
        _platform = parts.Platform;
        _balloons = new BalloonQueue(_icon, _loop);
        _coalescer = new InvocationCoalescer(TimeSpan.FromMilliseconds(settings.Integration.CoalesceMs), TimeSpan.FromSeconds(4), clock: () => _loop.Now);
        LoadRules();
        Jobs = new JobManager(() => Settings, () => GlobalRules, historyFile, _platform.Recycler);
        // The engine fingerprint names the encoders, and computing it chooses them for the process: it is logged with
        // the first job, never at start.
        Jobs.FirstJobStarting += () => AppLog.Info($"Engine fingerprint {Desktop.AboutInfo.EngineFingerprint()}");
        Jobs.JobFinished += j => _loop.Post(() => Guard("job", () => OnJobFinished(j)));
        Jobs.BusyChanged += busy => _loop.Post(() => Guard("busy", () => OnBusyChanged(busy)));
        Jobs.PasswordPrompt = AskPassword;
        Jobs.PasswordRejected = ForgetPassword;
        // Questions from the job's thread go to the window process; with no answer (it cannot start, or it ended while
        // asking) each takes the safe default: stop, cancel, do not open.
        Jobs.ConfirmLargeExpansion = (a, f, b) => Window!.AskFromWorker(ExpansionQuestion(a, f, b), "Extract anyway", "Stop", "Large archive", yesIsDefault: false);
        Jobs.ConfirmLargeKeyMemory = (a, need, limit) => Window!.AskFromWorker(JobManager.MemoryQuestion(a, need, limit), $"Use {JobManager.SizeWords(need)}", "Cancel", "More memory needed", yesIsDefault: false);
        Jobs.ConfirmSlowKeyDerivation = (_, q) => Window!.AskFromWorker(q, "Check anyway", "Cancel", "Slow password check", yesIsDefault: false);
        Jobs.ConfirmOpenAnyway = (_, q) => Window!.AskFromWorker(q, "Open anyway", "Cancel", "Osmium", yesIsDefault: false);
        if (Jobs.HistoryProblem is { } problem) AppLog.Warn(problem);
        _watch = new WatchFolderEngine { Settings = () => Settings, IsBusy = Jobs.IsBeingWritten };
        _watch.Paused += (folder, text) => _loop.Post(() => Guard("watch", () => OnWatchPaused(folder, text)));
        _staging = new StagingRecords(StagingRecords.DefaultFile, m => AppLog.Warn(m));
        _staging.Changed += () => _loop.Post(() => Guard("staging", () => Pushed?.Invoke(StagingPageNow())));
        Window = window(this);
        TrayMenu = new TrayMenu(BuildMenu);
    }

    public AppCommand Command { get; }
    public string? PipeName { get; }

    /// <summary>The settings in effect; replaced as a whole when edits are applied (never edited in place).</summary>
    public OsmiumSettings Settings { get; private set; }

    /// <summary>The rules every job starts from (rules.json).</summary>
    public RuleSet GlobalRules { get; private set; } = new();

    /// <summary>The one job manager; jobs run only in the tray process.</summary>
    public JobManager Jobs { get; }

    /// <summary>The window process's requests.</summary>
    public IWindow Window { get; }

    /// <summary>The notification-area menu's model.</summary>
    public TrayMenu TrayMenu { get; }

    /// <summary>The application icon's path (the tray draws its own icons from it at the taskbar's DPI).</summary>
    public string AppIcon => Path.Combine(AppContext.BaseDirectory, "osmium.ico");

    /// <summary>Why "Lend this PC" is on but no worker runs (invalid key, port in use…), or null.</summary>
    public string? WorkerError { get; private set; }

    /// <summary>Raised on the tray thread when a balloon is clicked, with the tag it was shown with (null: none).</summary>
    public event Action<string?>? BalloonClicked;

    /// <summary>Raised on the tray thread with each change the window must learn: job changes and progress, settings,
    /// the cluster's state, watch folders, the status line and new log lines.</summary>
    public event Action<LinkMessage>? Pushed;

    /// <summary>The menu's model, the timers, the IPC server and the icon start; then the command line is handled. Call
    /// once, on the tray thread.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        AddIcon(afterRestart: false, attempt: 1);
        _icon.SetTooltip("Osmium");
        AppLog.Changed += OnLogChanged;
        Wake();
        if (PipeName is not null)
        {
            _ipc = new IpcServer(PipeName, m => { _loop.Post(() => Guard("ipc", () => HandleMessage(m))); return Task.CompletedTask; });
            string? lastProblem = null;
            _ipc.Problem += why =>
            {
                if (why == lastProblem) return; // retried with a back-off; each distinct reason is logged once
                lastProblem = why;
                AppLog.Warn("The pipe for Explorer commands could not be opened (it is tried again): " + why);
            };
            _ipc.Start();
        }
        ApplyRuntimeSettings();
        ShowUnfinishedExtractions();
        if (Command.Kind == "invoke") HandleMessage(new IpcMessage { Verb = Command.Verb, Profile = Command.Profile, Args = Command.Paths ?? [] });
        else if (Command.Kind != "tray") ShowMain();
        AppLog.Info($"Osmium started ({(AppPaths.Portable ? "portable" : "installed")})");
        foreach (var w in _store.Warnings) AppLog.Warn("settings: " + w);
    }

    /// <summary>Answers a self-test run's requests; null outside a self-test run (they are refused).</summary>
    internal Func<SelfTestRequest, LinkMessage>? SelfTestHandler { get; set; }

    /// <summary>rules.json was saved: the window loads it again where it shows it.</summary>
    public void RulesSaved() => Pushed?.Invoke(new RulesChanged());

    public void LoadRules()
    {
        try { GlobalRules = File.Exists(AppPaths.RulesFile) ? RuleSet.Load(AppPaths.RulesFile, RuleSet.LayerGlobal) : new RuleSet(); }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
            AppLog.Error("rules.json could not be read: " + e.Message);
            GlobalRules = new RuleSet();
        }
    }

    // ------------------------------------------------------------------ passwords

    /// <summary>
    /// The password for <paramref name="archive"/>, called by job threads: the session cache first (when "Remember
    /// passwords until Osmium exits" is on), otherwise the window's password dialog; null when cancelled. Never on the
    /// tray's thread: it waits for the answer.
    /// </summary>
    public string? AskPassword(string archive)
    {
        if (_loop.IsLoopThread) throw new InvalidOperationException("A password is asked for from a job thread, never from the tray's thread.");
        string key = Path.GetFullPath(archive);
        bool retry;
        lock (_sessionPasswords)
        {
            retry = _retryPassword.Contains(key);
            if (!retry && Settings.Security.RememberForSession && _sessionPasswords.TryGetValue(key, out var cached)) return cached;
        }
        Task<string?>? asked = null;
        _loop.Context.Send(_ => asked = Window.AskPasswordAsync($"Password for {Path.GetFileName(archive)}", confirm: false, retry), null);
        string? password;
        try { password = asked!.GetAwaiter().GetResult(); }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { password = null; }
        // The retry mark goes with an answer or a cancel; a wrong password marks it again.
        lock (_sessionPasswords) _retryPassword.Remove(key);
        if (password is not null && Settings.Security.RememberForSession)
            lock (_sessionPasswords) _sessionPasswords[key] = password;
        return password;
    }

    /// <summary>The session cache's password for <paramref name="archive"/>, or null (the window's own prompts ask first).</summary>
    public string? CachedPassword(string archive)
    {
        lock (_sessionPasswords)
            return Settings.Security.RememberForSession && _sessionPasswords.TryGetValue(Path.GetFullPath(archive), out var p) ? p : null;
    }

    /// <summary>Keeps a password the window's prompt got, when "Remember passwords until Osmium exits" is on.</summary>
    public void RememberPassword(string archive, string password)
    {
        if (!Settings.Security.RememberForSession) return;
        lock (_sessionPasswords) _sessionPasswords[Path.GetFullPath(archive)] = password;
    }

    /// <summary>Forgets the session password of <paramref name="archive"/> (it was wrong); the next prompt for it, from
    /// a job or the Archives page, says the last one was wrong.</summary>
    public void ForgetPassword(string archive)
    {
        string key = Path.GetFullPath(archive);
        lock (_sessionPasswords)
        {
            _sessionPasswords.Remove(key);
            _retryPassword.Add(key);
        }
    }

    /// <summary>Whether the next prompt for <paramref name="archive"/> is the retry variant.</summary>
    internal bool RetryMarked(string archive)
    {
        lock (_sessionPasswords) return _retryPassword.Contains(Path.GetFullPath(archive));
    }

    /// <summary>The expansion question: "photos.zip expands to more than 1,000 times its size (about 1.2 TB)…".</summary>
    public static string ExpansionQuestion(string archive, double factor, long bytes) =>
        $"{Osmium.Core.Text.DisplayText.Escape(Path.GetFileName(archive))} expands to more than {(double.IsFinite(factor) ? Math.Floor(factor) : 1000):N0} times its size "
        + $"(about {TrayText.Bytes(bytes)}). Archives like this are sometimes made to fill the disk. Extract anyway?";

    // ------------------------------------------------------------------ settings

    /// <summary>
    /// Stores <paramref name="s"/> as the complete new settings and applies what changed. Callers start from a clone of
    /// <see cref="Settings"/> taken right before the change (the window's edits arrive as a <see cref="SettingsChange"/>
    /// through <see cref="ApplySettings"/>), so a stale copy never overwrites changes made elsewhere. When settings.json
    /// could not be read at the start, the settings in use are only the defaults: the file is read first and only what
    /// <paramref name="s"/> changed is saved over it; while it still cannot be read nothing is saved
    /// (<see cref="IOException"/>).
    /// </summary>
    public void SaveSettings(OsmiumSettings s)
    {
        var old = Settings;
        if (_store.Unreadable)
        {
            var real = _store.Load();
            if (_store.Unreadable) throw new IOException(_store.LastError ?? "settings.json cannot be read.");
            s = SettingsEdits.Rebase(old, s, real);
        }
        s.Cluster.ClusterKey = ClusterSettings.NormalizeClusterKey(s.Cluster.ClusterKey);
        bool startupChanged = s.General.StartWithWindows != old.General.StartWithWindows;
        bool integrationChanged = s.Integration.ContextMenu != old.Integration.ContextMenu
            || s.Integration.FileAssociation != old.Integration.FileAssociation
            || !s.Integration.QuickProfiles.SequenceEqual(old.Integration.QuickProfiles);
        static string WorkerConfig(OsmiumSettings x) => $"{x.Cluster.ClusterKey}|{x.Cluster.WorkerPort}|{x.Cluster.WorkerSlots}|{x.Cluster.WorkerMemoryMiB}";
        bool workerChanged = WorkerConfig(s) != WorkerConfig(old);
        _store.Save(s); // first: if the file cannot be written, nothing has changed
        Settings = s;
        try
        {
            if (!s.Security.RememberForSession) lock (_sessionPasswords) _sessionPasswords.Clear();
            if (integrationChanged) ApplyIntegration(s);
            else if (startupChanged) _platform.SetStartup(s.General.StartWithWindows);
            if (workerChanged && _worker is not null) StopWorker(); // restarted below with the new configuration
            ApplyRuntimeSettings();
            if (Jobs.AnyActive) _platform.SetBusy(true, s.Performance.Priority, s.Performance.KeepAwake);
        }
        finally { PushSettings(); Wake(); }
    }

    /// <summary>The window's settings edits: only the edited keys are taken over the current settings
    /// (<see cref="SettingsEdits.Apply"/>), so a setting changed meanwhile (the tray menu) is kept.</summary>
    public ApplySettingsReply ApplySettings(SettingsChange change)
    {
        OsmiumSettings merged;
        try { merged = SettingsEdits.Apply(Settings, change.Working, change.EditedKeys); }
        catch (ArgumentException e) { return new ApplySettingsReply(false, [e.Message]); }
        if (!change.EditedKeys.Contains("Cluster.ClusterKey", StringComparer.Ordinal)) merged.Cluster.ClusterKey = Settings.Cluster.ClusterKey;
        try { SaveSettings(merged); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("The settings could not be saved: " + e.Message);
            return new ApplySettingsReply(false, ["The settings could not be saved: " + e.Message]);
        }
        return new ApplySettingsReply(true, []);
    }

    /// <summary>A tray menu toggle: saved, or an error box says why nothing changed.</summary>
    private void SaveFromMenu(OsmiumSettings s)
    {
        try { SaveSettings(s); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowError("The settings could not be saved: " + e.Message); }
    }

    /// <summary>Saves a new cluster key (normalised; an invalid key is refused with the reason).</summary>
    public string? SaveClusterKey(string key)
    {
        string normalized = ClusterSettings.NormalizeClusterKey(key);
        if (normalized.Length > 0 && ClusterSettings.ValidateClusterKey(normalized) is { } problem) return problem;
        var s = Settings.Clone();
        s.Cluster.ClusterKey = normalized;
        try { SaveSettings(s); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "The settings could not be saved: " + e.Message; }
        return null;
    }

    /// <summary>Re-registers the per-user Explorer integration from settings (also used by "Repair").</summary>
    public bool ApplyIntegration(OsmiumSettings s)
    {
        bool ok = _platform.ApplyIntegration(s);
        AppLog.Info("Explorer integration updated");
        return ok;
    }

    /// <summary>The settings as the window gets them: a copy with the cluster key withheld.</summary>
    public SettingsState SettingsForWindow()
    {
        var copy = Settings.Clone();
        bool set = !string.IsNullOrWhiteSpace(copy.Cluster.ClusterKey);
        copy.Cluster.ClusterKey = "";
        var warnings = (_store.LastError is { } e ? [e] : Array.Empty<string>()).Concat(_store.Warnings).Select(LinkLimits.Name).ToList();
        return new SettingsState(copy, set) { Warnings = warnings };
    }

    private void PushSettings()
    {
        Pushed?.Invoke(SettingsForWindow());
        Pushed?.Invoke(new ClusterStateMessage(ClusterStateNow()));
        foreach (var page in WatchFolderPages()) Pushed?.Invoke(page);
    }

    private void ApplyRuntimeSettings()
    {
        bool want = Settings.Cluster.LendThisPc && !string.IsNullOrWhiteSpace(Settings.Cluster.ClusterKey);
        if (want && _worker is null) StartWorker();
        else if (!want && _worker is not null) StopWorker();
        if (!want) ClearWorkerProblem();
        SetupWatchFolders();
    }

    // ------------------------------------------------------------------ the cluster worker

    private void StartWorker()
    {
        ClusterKey key;
        try { key = ClusterKey.Parse(Settings.Cluster.ClusterKey); }
        catch (FormatException e)
        {
            _worker = null;
            ReportWorkerProblem("This PC is not lending itself: the saved cluster key is invalid. " + e.Message, "Not lending this PC: invalid cluster key");
            return;
        }
        // The notified flag stays: a worker that keeps failing on every settings save is not announced again.
        WorkerError = null;
        _platform.SetBusy(true, Settings.Performance.Priority, Jobs.AnyActive && Settings.Performance.KeepAwake); // serving workers runs at the set priority
        _workerWarning = null;
        AppLog.Info($"Engine fingerprint {Desktop.AboutInfo.EngineFingerprint()}");
        _workerCts = new CancellationTokenSource();
        _worker = new WorkerServer(new WorkerOptions
        {
            Key = key,
            Port = Settings.Cluster.WorkerPort,
            Slots = Settings.Cluster.WorkerSlots > 0 ? Settings.Cluster.WorkerSlots : Environment.ProcessorCount,
            Memory = Settings.Cluster.WorkerMemoryMiB > 0 ? (long)Settings.Cluster.WorkerMemoryMiB << 20 : MemoryBudgets.Default() / 2,
            Log = m => AppLog.Info("worker: " + m),
        });
        var w = _worker;
        var token = _workerCts.Token;
        _workerTask = Task.Run(async () =>
        {
            try { await w.RunAsync(token); }
            catch (Exception e)
            {
                AppLog.Error("worker stopped: " + e.Message);
                if (!token.IsCancellationRequested) _loop.Post(() => OnWorkerFailed(w, e.Message));
            }
        });
    }

    /// <summary>The worker ended on its own (e.g. the port is in use): show that instead of claiming it runs.</summary>
    private void OnWorkerFailed(WorkerServer w, string message)
    {
        if (!ReferenceEquals(_worker, w)) return;
        _worker = null;
        _workerTask = null;
        _workerCts = null;
        if (!Jobs.AnyActive) _platform.SetBusy(false, Settings.Performance.Priority, keepAwake: false);
        ReportWorkerProblem($"This PC is not lending itself: the worker stopped ({message}).", "Not lending this PC: the worker stopped");
        Pushed?.Invoke(new ClusterStateMessage(ClusterStateNow()));
        Wake();
    }

    /// <summary>Shown on the Cluster page and in the tray tooltip; announced once per distinct problem.</summary>
    private void ReportWorkerProblem(string message, string tooltip)
    {
        WorkerError = message;
        _workerWarning = tooltip;
        if (message == _workerErrorNotified) return; // every settings change retries; report a problem once
        _workerErrorNotified = message;
        AppLog.Error(message);
        if (Settings.General.Notifications != NotificationMode.None)
            Notify(NotifyKind.Warning, "Osmium is not lending this PC", message, ClusterTag);
    }

    private void ClearWorkerProblem()
    {
        WorkerError = null;
        _workerWarning = null;
        _workerErrorNotified = null;
    }

    private void StopWorker()
    {
        _workerCts?.Cancel();
        // wait for the listener to close so a restart can bind the same port again
        try { _workerTask?.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        bool was = _worker is not null;
        _worker = null;
        _workerTask = null;
        if (was && !Jobs.AnyActive) _platform.SetBusy(false, Settings.Performance.Priority, keepAwake: false);
    }

    /// <summary>The cluster's state as the Cluster page shows it.</summary>
    public ClusterState ClusterStateNow()
    {
        var c = Settings.Cluster;
        string status = _worker is not null ? "Lending this PC"
            : WorkerError is { } e ? e
            : c.LendThisPc ? "Not lending this PC: no cluster key"
            : "Off";
        return new ClusterState(_worker is not null, c.UseWorkers, LinkLimits.Name(status), _workerWarning);
    }

    /// <summary>The workers that answer on this network with the saved key, then the configured ones, each checked.</summary>
    public async Task<IReadOnlyList<string>> FindWorkersAsync()
    {
        if (string.IsNullOrWhiteSpace(Settings.Cluster.ClusterKey)) return [];
        ClusterKey key;
        try { key = ClusterKey.Parse(Settings.Cluster.ClusterKey); }
        catch (FormatException) { return []; }
        var lines = new List<string>();
        var endpoints = (await Discovery.ProbeAsync(key, TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false))
            .Select(f => f.Endpoint).Concat(Settings.Cluster.Workers).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var endpoint in endpoints)
        {
            try
            {
                await using var n = await RemoteNode.ConnectAsync(endpoint, key, null, CancellationToken.None).ConfigureAwait(false);
                lines.Add($"{n.Name} — {endpoint} — {n.Slots} slots — OK, authenticated, {TrayText.Bytes(n.Memory)} memory");
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or InvalidDataException or OperationCanceledException)
            {
                lines.Add($"{endpoint} — error: {e.Message}");
            }
        }
        return lines.Select(LinkLimits.Name).ToList();
    }

    // ------------------------------------------------------------------ watch folders

    /// <summary>Starts a watcher for each enabled watch folder (once per folder; nested folders too, each event goes to
    /// the most specific one). Watchers are made again only when the watch settings changed, or after one failed.</summary>
    private void SetupWatchFolders(bool force = false)
    {
        var w = Settings.Watch;
        string key = string.Join("|", w.Enabled, Settings.Security.EncryptByDefault,
            string.Join(";", w.Folders.Select(f => $"{f.Enabled}:{f.Path}:{f.IncludeSubfolders}")));
        if (!force && key == _watchKey) { PushWatch(); return; }
        _watchKey = key;
        foreach (var x in _watchers) x.Dispose();
        _watchers.Clear();
        if (w.Enabled)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cfg in w.Folders.Where(f => f.Enabled && Directory.Exists(f.Path)))
            {
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cfg.Path));
                if (!seen.Add(full)) { AppLog.Warn($"watch folder {cfg.Path} is listed twice; it is watched once"); continue; }
                try { _watchers.Add(Watch(cfg)); _watch.ReportError(cfg.Path, null); }
                catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    _watch.ReportError(cfg.Path, e.Message);
                    AppLog.Warn($"watch folder {cfg.Path}: {e.Message}");
                }
            }
        }
        PushWatch();
    }

    private FileSystemWatcher Watch(WatchFolderConfig cfg)
    {
        var started = DateTime.UtcNow;
        var fsw = new FileSystemWatcher(cfg.Path)
        {
            IncludeSubdirectories = cfg.IncludeSubfolders,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.Attributes,
        };
        fsw.Created += (_, e) => Touch(cfg, e.FullPath);
        fsw.Changed += (_, e) => Touch(cfg, e.FullPath);
        fsw.Renamed += (_, e) => Touch(cfg, e.FullPath);
        fsw.Error += (_, e) =>
        {
            string why = e.GetException().Message;
            AppLog.Warn($"watch folder {cfg.Path}: {why}");
            _loop.Post(() => Guard("watch", () => OnWatcherError(cfg, why, started)));
        };
        fsw.EnableRaisingEvents = true;
        return fsw;
    }

    /// <summary>The one rule for which files a watch folder takes, when an event arrives and when it settles: it exists
    /// and is not hidden, system or offline (a cloud placeholder).</summary>
    internal static (long Size, DateTime Mtime)? Eligible(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || (fi.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.Offline)) != 0) return null;
            return (fi.Length, fi.LastWriteTimeUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private void Touch(WatchFolderConfig cfg, string path)
    {
        if (Eligible(path) is { } st)
        {
            _watch.Touch(cfg, path, st.Size, st.Mtime);
            _loop.Post(Wake); // the refresh turns settled files into jobs
        }
    }

    /// <summary>A watcher failed (its buffer overflowed, or the folder went away): it is made again after a pause, and
    /// the files changed since it started are looked at again, so a burst is not lost.</summary>
    private void OnWatcherError(WatchFolderConfig cfg, string why, DateTime started)
    {
        _watch.ReportError(cfg.Path, why);
        PushWatch();
        _rewatch?.Dispose();
        _rewatch = _loop.After(TimeSpan.FromSeconds(5), () => Guard("watch", () =>
        {
            _rewatch = null;
            SetupWatchFolders(force: true);
            if (!Directory.Exists(cfg.Path)) return;
            var options = new EnumerationOptions { RecurseSubdirectories = cfg.IncludeSubfolders, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            int n = 0;
            foreach (var f in new DirectoryInfo(cfg.Path).EnumerateFiles("*", options))
            {
                if (++n > 100_000) break;
                if (f.LastWriteTimeUtc >= started.AddMinutes(-1)) Touch(cfg, f.FullName);
            }
        }));
    }

    private void OnWatchPaused(string folder, string text)
    {
        AppLog.Warn($"watch folder {folder}: {text}");
        if (Settings.General.Notifications != NotificationMode.None)
            Notify(NotifyKind.Warning, "Watch folder paused",
                TrayText.Truncate($"{folder}: encryption is on, but this folder has no password, so its files are not compressed.", TrayText.BalloonBodyMax), "settings");
        PushWatch();
    }

    private void PushWatch()
    {
        foreach (var page in WatchFolderPages()) Pushed?.Invoke(page);
    }

    /// <summary>The watch folders' states, paged.</summary>
    public IEnumerable<WatchFoldersPage> WatchFolderPages() =>
        LinkLimits.Pages(Settings.Watch.Folders.Select(f => LinkLimits.Cap(new WatchFolderState(f.Path, _watch.StateOf(f).Text, null, null))).ToList(),
            (items, page, last) => new WatchFoldersPage(items) { Page = page, Last = last });

    // ------------------------------------------------------------------ unfinished Extract here folders

    public const string StagingTag = "staging:";

    /// <summary>One balloon per unfinished Extract here folder after a crash; the Jobs page shows the same records, so
    /// they are reachable when a balloon is suppressed. Not answered, a record stays for the next start.</summary>
    private void ShowUnfinishedExtractions()
    {
        foreach (var p in _staging.Pending())
            Notify(NotifyKind.Info, "Osmium stopped before it finished extracting", TrayText.Truncate(StagingText(p), TrayText.BalloonBodyMax), StagingTag + p.Record.Id);
        Pushed?.Invoke(StagingPageNow());
    }

    private static string StagingText(StagingPending p) =>
        $"Osmium stopped before it finished extracting {Osmium.Core.Text.DisplayText.Escape(Path.GetFileName(p.Record.Archive))}. "
        + $"{p.Files:N0} file{(p.Files == 1 ? " is" : "s are")} in {Osmium.Core.Text.DisplayText.Message(p.Record.Staging)}.";

    /// <summary>The pending records as the window shows them.</summary>
    public StagingPage StagingPageNow() =>
        new([.. _staging.Pending().Select(p => new StagingItem(p.Record.Id, p.Record.Archive, StagingText(p), p.Record.CreatedUtc))]);

    /// <summary>Finish (move the files where Extract here puts them) or leave a record, and show the result in Explorer.</summary>
    public void DecideStaging(string id, bool finish)
    {
        var p = _staging.Pending().FirstOrDefault(x => x.Record.Id == id);
        if (p is null) return;
        string? where = finish ? _staging.Finish(p.Record) : _staging.Leave(p.Record);
        if (where is not null) _platform.Reveal(where);
    }

    /// <summary>A click on a staging balloon: Finish moves the files; anything else (Leave as it is, or no answer because
    /// the window process could not ask) shows the folder and keeps the record, which the Jobs page also offers.</summary>
    private async Task AskStagingAsync(string id)
    {
        var p = _staging.Pending().FirstOrDefault(x => x.Record.Id == id);
        if (p is null) return;
        if (await Window.AskAsync(StagingText(p) + " Finish now? Osmium moves the files where Extract here puts them.", "Finish", "Leave as it is", "Osmium", yesIsDefault: true))
            DecideStaging(id, finish: true);
        else _platform.Reveal(p.Record.Staging);
    }

    // ------------------------------------------------------------------ IPC and Explorer verbs

    /// <summary>A message forwarded by a second <c>Osmium.App.exe</c> (Explorer verbs, <c>show</c>, <c>--quit</c>).</summary>
    public void HandleMessage(IpcMessage m)
    {
        switch (m.Type)
        {
            case "show": ShowMain(m.Page); break;
            case "quit": _ = ExitAppAsync(confirm: false); break;
            case "invoke": _coalescer.Add(m); Wake(); break;
        }
    }

    /// <summary>A batch of Explorer invocations of one verb, coalesced (100 ms window).</summary>
    public async Task HandleBatchAsync(InvocationBatch b)
    {
        AppLog.Info($"shell: {b.Verb} ({b.Paths.Count} item(s))");
        switch (b.Verb)
        {
            case "compress-dialog" or "sendto":
                // The Compress page ticks Encrypt itself when "Encrypt new archives by default" is on.
                await Window.AddPathsAsync(b.Paths);
                break;
            case "compress-quick":
            {
                if (await OutputFor(b.Paths, ".osa", "Osmium archive|*.osa") is not { } output) break;
                string? password = null;
                if (Settings.Security.EncryptByDefault)
                {
                    // Asked twice in the window process; Cancel, or no answer, queues nothing and writes nothing.
                    password = await Window.AskPasswordAsync($"Password for {Path.GetFileName(output)}", confirm: true, retry: false);
                    if (password is null) { AppLog.Info("shell: compress-quick canceled at the password"); break; }
                }
                Enqueue(new JobRequest { Kind = JobKind.Compress, Inputs = [.. b.Paths], Output = output, Profile = b.Profile, Password = password, Origin = "shell" });
                break;
            }
            case "zip":
            {
                if (Settings.Security.EncryptByDefault
                    && !await Window.AskAsync(ZipUnencryptedQuestion, "Make ZIP file", "Cancel", "Osmium", yesIsDefault: false))
                    break;
                if (await OutputFor(b.Paths, ".zip", "ZIP file|*.zip") is not { } output) break;
                Enqueue(new JobRequest { Kind = JobKind.Compress, Inputs = [.. b.Paths], Output = output, Origin = "shell" });
                break;
            }
            case "extract-here":
                foreach (var a in b.Paths)
                    Enqueue(new JobRequest { Kind = JobKind.Extract, Inputs = [a], Output = Path.GetDirectoryName(a)!, SmartFolder = true });
                break;
            case "extract-to":
                foreach (var a in b.Paths)
                {
                    string dir = Path.GetDirectoryName(a)!;
                    Enqueue(new JobRequest { Kind = JobKind.Extract, Inputs = [a], Output = ExtractTarget.Unique(dir, Osmium.Core.Archives.ArchiveSources.StemOf(a), isFolder: true, ExtractTarget.Exists) });
                }
                break;
            case "test":
                foreach (var a in b.Paths) Enqueue(new JobRequest { Kind = JobKind.Test, Inputs = [a] });
                break;
            case "open":
                if (b.Paths.Count > 0) await Window.OpenArchiveAsync(b.Paths[0]);
                else await Window.ShowAsync("Archives");
                break;
        }
    }

    public const string ZipUnencryptedQuestion =
        "Encrypt new archives by default is on, but ZIP files made by Osmium are not encrypted. Make an unencrypted ZIP file anyway?";

    /// <summary>Where a quick compression writes: next to the items, in the configured output folder, or where the
    /// save picker says (when the setting asks, or when the items lie in several folders). Null when the picker was
    /// cancelled or the window process could not ask.</summary>
    private async Task<string?> OutputFor(IReadOnlyList<string> paths, string extension, string fileType)
    {
        string? folder = Settings.General.Output == OutputLocation.Folder && Directory.Exists(Settings.General.OutputFolder) ? Settings.General.OutputFolder : null;
        string output = InvocationCoalescer.ArchiveNameFor(paths, extension, folder);
        bool ask = Settings.General.Output == OutputLocation.Ask || (folder is null && InvocationCoalescer.ParentsOf(paths).Count > 1);
        if (!ask) return output;
        return await Window.PickSaveFileAsync("Save the archive as", Path.GetFileName(output), [fileType]);
    }

    /// <summary>Queues a job and tells the window at once.</summary>
    public Guid Enqueue(JobRequest request)
    {
        Guid id;
        try { id = Jobs.Enqueue(request); }
        catch (InvalidOperationException e)
        {
            // Osmium is exiting: nothing new starts.
            request.Password = null;
            AppLog.Warn(e.Message);
            return Guid.Empty;
        }
        PushJobs();
        Wake();
        return id;
    }

    /// <summary>Pause, resume or cancel a job, or act on all of them (the window's buttons, the tray menu).</summary>
    public void Control(JobAction action, Guid? job)
    {
        switch (action)
        {
            case JobAction.Pause when job is { } id: Jobs.Pause(id); _pauses.Paused(id); break; // stays paused on AC
            case JobAction.Resume when job is { } id: Jobs.Resume(id); _pauses.Resumed(id, OnBatteryNow); break; // and stays running on battery
            case JobAction.Cancel when job is { } id: Jobs.Cancel(id); break;
            case JobAction.PauseAll: Jobs.PauseAll(); break;
            case JobAction.ResumeAll:
                Jobs.ResumeAll();
                _pauses.ResumedAll(Jobs.Snapshot().Where(j => j.IsActive).Select(j => j.Id), OnBatteryNow);
                break;
            case JobAction.ClearFinished:
                Jobs.ClearFinished();
                foreach (var page in JobPages()) Pushed?.Invoke(page);
                break;
        }
        PushJobs();
        Wake();
    }

    /// <summary>The jobs, capped and paged, as sent on connect; what was sent is recorded so that later changes follow.</summary>
    public IEnumerable<JobsPage> JobPages()
    {
        var jobs = Jobs.Snapshot();
        _feed.Sent(jobs);
        return LinkLimits.Pages(jobs.Select(LinkLimits.Cap).ToList(), (items, page, last) => new JobsPage(items) { Page = page, Last = last });
    }

    private void PushJobs()
    {
        foreach (var m in _feed.Changes(Jobs.Snapshot())) Pushed?.Invoke(m);
    }

    // ------------------------------------------------------------------ the window

    /// <summary>Asks the window process to show the main window on <paramref name="page"/> (Compress when null).</summary>
    public void ShowMain(string? page = null, string? select = null) => _ = Window.ShowAsync(page ?? "Compress", select);

    /// <summary>The menu's "Compress files…": the window's open picker, then the Compress page with the files.</summary>
    private async Task CompressFilesAsync()
    {
        var files = await Window.PickFilesAsync("Compress files", [], multiple: true);
        if (files.Count > 0) await Window.AddPathsAsync(files);
    }

    private async Task CompressFolderAsync()
    {
        if (await Window.PickFolderAsync("Compress a folder") is { } folder) await Window.AddPathsAsync([folder]);
    }

    private async Task ExtractArchiveAsync()
    {
        var files = await Window.PickFilesAsync("Open an archive", ["Osmium archive|*.osa"], multiple: false);
        if (files.Count > 0) await Window.OpenArchiveAsync(files[0]);
    }

    // ------------------------------------------------------------------ the menu

    /// <summary>The menu's items, built as today's app builds its menu, fresh each time it opens.</summary>
    private IReadOnlyList<TrayMenuItem> BuildMenu()
    {
        var items = new List<TrayMenuItem>();
        var jobs = Jobs.Snapshot();
        // Job names are file names: '&' must be doubled in menu text (it would underline the next letter).
        items.Add(new TrayMenuItem(TrayText.MenuText(TrayText.Tooltip(jobs)), Enabled: false));
        items.Add(TrayMenuItem.Separator);
        items.Add(new TrayMenuItem("&Open Osmium", () => ShowMain(), Default: true));
        items.Add(new TrayMenuItem("Compress &files…", () => _ = CompressFilesAsync()));
        items.Add(new TrayMenuItem("Compress f&older…", () => _ = CompressFolderAsync()));
        items.Add(new TrayMenuItem("&Extract archive…", () => _ = ExtractArchiveAsync()));
        items.Add(TrayMenuItem.Separator);

        var profiles = Enum.GetValues<ProfileName>().Select(p => new TrayMenuItem(p.ToString(), () =>
        {
            var s = Settings.Clone();
            s.Compression.Profile = p;
            SaveFromMenu(s);
        }, Checked: Settings.Compression.Profile == p)).ToList();
        items.Add(new TrayMenuItem("Default &profile", Submenu: profiles));

        var recent = new List<TrayMenuItem>();
        foreach (var j in jobs.Where(j => !j.IsActive).TakeLast(6).Reverse())
        {
            var text = j.State == JobState.Completed && j.Kind == JobKind.Compress && j.LeftOut == 0
                ? $"{TrayText.Name(j)} — {TrayText.Bytes(j.BytesIn)} → {TrayText.Bytes(j.BytesOut)}"
                : $"{TrayText.Name(j)} — {(j.State == JobState.Completed ? TrayText.FinishedStatus(j) : j.State.ToString())}";
            string? output = j.Output is { Length: > 0 } o ? o : null;
            recent.Add(new TrayMenuItem(TrayText.MenuText(TrayText.Truncate(text, 70)), output is null ? null : () => _platform.Reveal(output)));
        }
        if (recent.Count == 0) recent.Add(new TrayMenuItem("(none)", Enabled: false));
        recent.Add(TrayMenuItem.Separator);
        recent.Add(new TrayMenuItem("Show &all jobs", () => ShowMain("Jobs")));
        items.Add(new TrayMenuItem("&Recent jobs", Submenu: recent));
        items.Add(TrayMenuItem.Separator);

        items.Add(new TrayMenuItem(Jobs.PausedAll ? "Res&ume all jobs" : "P&ause all jobs",
            () => Control(Jobs.PausedAll ? JobAction.ResumeAll : JobAction.PauseAll, null)));
        items.Add(new TrayMenuItem(Settings.Watch.Enabled && _watchers.Count == 0 ? "&Watch folders (not running)" : "&Watch folders", () =>
        {
            var s = Settings.Clone();
            s.Watch.Enabled = !s.Watch.Enabled;
            SaveFromMenu(s);
        }, Checked: Settings.Watch.Enabled, Enabled: Settings.Watch.Enabled || Settings.Watch.Folders.Count > 0));
        // The check shows the setting; whether a worker really runs is in the text (and on the Cluster page).
        bool lending = Settings.Cluster.LendThisPc;
        bool noKey = string.IsNullOrWhiteSpace(Settings.Cluster.ClusterKey);
        items.Add(new TrayMenuItem(lending && (WorkerError is not null || noKey) ? "&Lend this PC to the cluster (not running)" : "&Lend this PC to the cluster", () =>
        {
            var s = Settings.Clone();
            s.Cluster.LendThisPc = !s.Cluster.LendThisPc;
            SaveFromMenu(s);
        }, Checked: lending, Enabled: lending || !noKey));
        items.Add(TrayMenuItem.Separator);
        items.Add(new TrayMenuItem("&Settings…", () => ShowMain("Settings")));
        items.Add(new TrayMenuItem("A&bout Osmium…", () => ShowMain("About")));
        items.Add(new TrayMenuItem("E&xit", () => _ = ExitAppAsync(confirm: true)));
        return items;
    }

    // ------------------------------------------------------------------ notifications

    /// <summary>Shows a balloon of <paramref name="kind"/>; balloons are queued, never overwritten, and a click raises
    /// <see cref="BalloonClicked"/> with <paramref name="tag"/>. Title and body are truncated by <c>TrayText</c>'s
    /// limits and never carry a password.</summary>
    public void Notify(NotifyKind kind, string title, string body, string? tag)
    {
        AppLog.Info($"notification ({kind}): {title}");
        _balloons.Enqueue(kind, title, body, tag);
    }

    private void OnJobFinished(JobSnapshot j)
    {
        AppLog.Info($"job {j.Name}: {j.State}{(j.Error is null ? "" : " — " + j.Error)}");
        PushJobs();
        if (j.State == JobState.Completed && j.Kind is JobKind.Compress or JobKind.Extract && Settings.General.OpenFolderWhenDone && j.Output is { Length: > 0 }) _platform.Reveal(j.Output);
        var mode = Settings.General.Notifications;
        if (mode == NotificationMode.None || (mode == NotificationMode.FailuresOnly && j.State != JobState.Failed)) return;
        _recentFinished.Add(j);
        // aggregate completions that arrive close together
        _aggregate ??= _loop.After(TimeSpan.FromMilliseconds(1500), () =>
        {
            _aggregate = null;
            if (_recentFinished.Count == 1)
            {
                var only = _recentFinished[0];
                var (title, body, _) = TrayText.Completion(only);
                Notify(TrayText.CompletionKind(only), title, body, JobTagPrefix + only.Id.ToString("D"));
            }
            else if (_recentFinished.Count > 1)
            {
                var (title, body) = TrayText.Aggregate(_recentFinished);
                Notify(NotifyKind.Info, title, body, JobsTag);
            }
            _recentFinished.Clear();
        });
    }

    /// <summary>A native error box.</summary>
    public void ShowError(string text)
    {
        AppLog.Error(text);
        _platform.ShowError(text);
    }

    /// <summary>Jobs started or all ended: the priority follows the settings (also while this PC serves workers), and
    /// when the queue empties the memory a large job used is given back with one compacting collection.</summary>
    private void OnBusyChanged(bool busy)
    {
        _platform.SetBusy(busy || _worker is not null, Settings.Performance.Priority, busy && Settings.Performance.KeepAwake);
        Wake();
        if (busy) return;
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        AppLog.Info("Jobs finished; their memory was given back.");
    }

    /// <summary>What a balloon's tag opens: a job → Jobs with that job selected; the cluster's warning → Cluster;
    /// several jobs → Jobs; anything else (or a click with no recorded show) → the main window.</summary>
    private void OpenForTag(bool known, string? tag)
    {
        BalloonClicked?.Invoke(known ? tag : null);
        if (!known || tag is null) { ShowMain(); return; }
        if (tag == WindowLauncher.HungTag && Window is WindowLauncher launcher) launcher.CloseHung();
        else if (tag.StartsWith(JobTagPrefix, StringComparison.Ordinal)) ShowMain("Jobs", tag[JobTagPrefix.Length..]);
        else if (tag == JobsTag) ShowMain("Jobs");
        else if (tag == ClusterTag) ShowMain("Cluster");
        else if (tag.StartsWith(StagingTag, StringComparison.Ordinal)) _ = GuardAsync("staging", () => AskStagingAsync(tag[StagingTag.Length..]));
        else if (tag == "settings") ShowMain("Settings");
        else ShowMain();
    }

    // ------------------------------------------------------------------ timers

    /// <summary>Timer and menu handlers never throw: errors are logged once per distinct message.</summary>
    private void Guard(string what, Action a)
    {
        try { a(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            string key = what + ":" + e.Message;
            if (key != _lastTickError) { _lastTickError = key; AppLog.Error($"{what}: {e}"); }
        }
    }

    /// <summary>The timers run only while something needs them: the 100 ms tick while Explorer verbs wait to be
    /// batched, jobs are active or log lines wait to be sent; the 500 ms refresh while jobs are active, watch-folder files
    /// wait to settle or jobs are paused for the battery. Whatever makes them needed again (a verb, a job, a log line, a
    /// watched file) wakes them.</summary>
    public void Wake()
    {
        if (_exiting || !_started) return;
        _fast ??= _loop.Every(TimeSpan.FromMilliseconds(100), () => Guard("shell", Tick100));
        _slow ??= _loop.Every(TimeSpan.FromMilliseconds(500), () => Guard("refresh", Refresh));
    }

    /// <summary>Whether a timer runs (tests).</summary>
    internal bool TimersRunning => _fast is not null || _slow is not null;

    private IDisposable? _fast, _slow;
    private int _logDirty;

    private void OnLogChanged()
    {
        // Any thread: wake the tray thread once per burst of lines.
        if (Interlocked.Exchange(ref _logDirty, 1) == 0) _loop.Post(Wake);
    }

    /// <summary>Every 100 ms while needed: the Explorer verbs that are due, the jobs' changes (at most ten a second) and
    /// new log lines.</summary>
    private void Tick100()
    {
        foreach (var b in _coalescer.Due()) _ = GuardAsync("shell", () => HandleBatchAsync(b));
        PushJobs();
        Interlocked.Exchange(ref _logDirty, 0);
        PushLog();
        if (!_coalescer.HasPending && !Jobs.AnyActive && Volatile.Read(ref _logDirty) == 0) { _fast?.Dispose(); _fast = null; }
    }

    private async Task GuardAsync(string what, Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) when (e is not OutOfMemoryException) { Guard(what, () => throw e); }
    }

    private void PushLog()
    {
        if (Pushed is null) return;
        var all = AppLog.Snapshot();
        int from = 0;
        if (_lastLogSent is not null)
        {
            from = all.Count;
            for (int i = all.Count - 1; i >= 0; i--)
                if (ReferenceEquals(all[i], _lastLogSent)) { from = i + 1; break; }
            if (from == all.Count && !ReferenceEquals(all.LastOrDefault(), _lastLogSent)) from = 0;
        }
        if (from >= all.Count) return;
        _lastLogSent = all[^1];
        var fresh = all.Skip(from).Select(LinkLimits.Cap).ToList();
        foreach (var page in LinkLimits.Pages(fresh, (items, _, _) => new LogPage(items)))
            Pushed.Invoke(new LogAppended(page.Entries));
    }

    /// <summary>The log's last entries, paged, as sent on connect (later lines follow as they are written).</summary>
    public IEnumerable<LogPage> LogPages()
    {
        var all = AppLog.Snapshot();
        _lastLogSent = all.LastOrDefault();
        return LinkLimits.Pages(all.Select(LinkLimits.Cap).ToList(), (items, page, last) => new LogPage(items) { Page = page, Last = last });
    }

    /// <summary>The status line's segments: the jobs, the default profile and the worker.</summary>
    public IReadOnlyList<string> StatusNow()
    {
        var jobs = Jobs.Snapshot();
        int running = jobs.Count(j => j.State == JobState.Running), queued = jobs.Count(j => j.State == JobState.Queued);
        string first = running + queued == 0 ? "Idle" : running > 0 ? $"{running} running" + (queued > 0 ? $", {queued} queued" : "") : $"{queued} queued";
        string worker = _worker is not null ? "Worker: on" : WorkerError is not null ? "Worker: not running" : "Worker: off";
        return [first, $"Profile: {Settings.Compression.Profile}", worker];
    }

    private void Refresh()
    {
        RefreshNow();
        if (!Jobs.AnyActive && _watch.PendingCount == 0 && !_pauses.AnyBatteryPaused) { _slow?.Dispose(); _slow = null; }
    }

    /// <summary>Which jobs the battery paused, and which the user paused or resumed (<see cref="BatteryPauses"/>).</summary>
    private readonly BatteryPauses _pauses = new();

    private bool OnBatteryNow => Settings.Performance.PauseOnBattery && _platform.OnBattery;

    private void RefreshNow()
    {
        var jobs = Jobs.Snapshot();
        var tip = TrayText.Tooltip(jobs, _workerWarning);
        if (tip != _lastTooltip) { _icon.SetTooltip(tip); _lastTooltip = tip; }
        var active = jobs.FirstOrDefault(j => j.State is JobState.Running or JobState.Paused);
        var progress = active is null ? null : new TrayProgress(TrayText.Bucket(active.Fraction), active.State == JobState.Paused, false);
        if (progress != _lastProgress) { _icon.SetProgress(progress); _lastProgress = progress; }
        var status = StatusNow();
        if (!status.SequenceEqual(_lastStatus)) { _lastStatus = status; Pushed?.Invoke(new StatusLine(status)); }

        // Pause on battery: each job that runs or waits is paused and remembered; on AC power only those resume.
        var (pause, resume) = _pauses.Step(OnBatteryNow, Jobs.PausedAll, jobs);
        foreach (var j in pause)
        {
            Jobs.Pause(j.Id);
            AppLog.Info($"paused on battery: {j.Name}");
        }
        if (resume.Count > 0)
        {
            foreach (var id in resume) Jobs.Resume(id);
            AppLog.Info($"resumed on AC power: {resume.Count} job(s)");
        }

        // settled watch-folder files become jobs
        foreach (var (cfg, path) in _watch.Tick(Eligible))
        {
            var outDir = Path.Combine(cfg.Path, WatchFolderEngine.OutputSubfolderOf(cfg));
            Directory.CreateDirectory(outDir);
            Enqueue(new JobRequest
            {
                Kind = JobKind.Compress, Inputs = [path], Profile = cfg.Profile.ToString().ToLowerInvariant(), Origin = "watch",
                Output = InvocationCoalescer.Unique(Path.Combine(outDir, Path.GetFileName(path) + ".osa")),
            });
        }
    }

    // ------------------------------------------------------------------ exit

    /// <summary>Exits Osmium: with <paramref name="confirm"/>, asks first through the window when jobs run (and
    /// "Confirm exit while jobs run" is on) or pages hold unsaved edits (naming them) and exits only on Exit; then ends
    /// the window process, stops the jobs cleanly, removes the icon and ends the message loop.</summary>
    public void ExitApp(bool confirm) => _ = ExitAppAsync(confirm);

    /// <summary><see cref="ExitApp"/>; true when Osmium exits.</summary>
    public async Task<bool> ExitAppAsync(bool confirm)
    {
        if (_exiting) return true;
        if (confirm)
        {
            var unsaved = await Window.UnsavedPagesAsync();
            var operations = await Window.RunningOperationsAsync();
            if (TrayText.ExitQuestion(Settings.General.ConfirmExit && Jobs.AnyActive, unsaved, operations) is { } question
                && !await Window.AskAsync(question, "Exit", "Keep running", "Osmium", yesIsDefault: false))
                return false;
        }
        if (_exiting) return true;
        _exiting = true;
        AppLog.Info("Osmium is exiting");
        await Window.ExitAsync();
        Stop();
        _loop.Quit();
        return true;
    }

    /// <summary>Stops the jobs cleanly (part files keep their names), saves the history and removes the icon.</summary>
    private void Stop()
    {
        foreach (var t in _timers) t.Dispose();
        _timers.Clear();
        _fast?.Dispose();
        _slow?.Dispose();
        _fast = _slow = null;
        AppLog.Changed -= OnLogChanged;
        _aggregate?.Dispose();
        _iconRetry?.Dispose();
        _balloons.Clear();
        Jobs.Dispose();
        HideIcon();
    }

    public void HideIcon()
    {
        if (!_iconAdded) return;
        _iconAdded = false;
        try { _icon.Remove(); } catch (ObjectDisposedException) { }
    }

    // ------------------------------------------------------------------ the hidden window's events

    /// <summary>How often and how many times an icon Windows refused is added again (the taskbar may not be ready yet
    /// when Explorer has just started or restarted).</summary>
    public static readonly TimeSpan IconRetry = TimeSpan.FromSeconds(1);
    public const int IconAttempts = 30;

    void ITrayEvents.OnTaskbarCreated()
    {
        AppLog.Info("Explorer restarted (TaskbarCreated)");
        _iconRetry?.Dispose();
        AddIcon(afterRestart: true, attempt: 1);
    }

    private IDisposable? _iconRetry;

    private void AddIcon(bool afterRestart, int attempt)
    {
        _iconRetry = null;
        _iconAdded = _icon.Add();
        if (_iconAdded)
        {
            _lastTooltip = null;
            _lastProgress = null;
            Refresh();
            AppLog.Info(afterRestart ? "Notification-area icon added again after Explorer restarted" : "Notification-area icon added");
            return;
        }
        if (attempt == 1) AppLog.Warn("The notification-area icon could not be added yet; it is tried again every second.");
        if (attempt < IconAttempts) _iconRetry = _loop.After(IconRetry, () => AddIcon(afterRestart, attempt + 1));
        else AppLog.Warn("The notification-area icon could not be added; it is tried again when Explorer restarts.");
    }

    void ITrayEvents.OnThemeChanged()
    {
        _platform.ApplyMenuTheme();
        _lastProgress = null; // the frames are redrawn for the taskbar's colours
        Refresh();
    }

    bool ITrayEvents.OnQueryEndSession()
    {
        AppLog.Info("Windows asked Osmium to close");
        return true;
    }

    void ITrayEvents.OnEndSession()
    {
        if (_exiting) return;
        _exiting = true;
        AppLog.Info("The Windows session ends: jobs stop and Osmium exits");
        _ = Window.ExitAsync();
        Stop();
        // Windows gives a few seconds; the window process is waited for within them (on its own end, not on this
        // thread's queue, which does not run while it waits).
        if (Window is WindowLauncher launcher && !launcher.WaitForExit(TimeSpan.FromSeconds(4))) launcher.CloseHung();
        _loop.Quit();
    }

    void ITrayEvents.OnIconOpen() => ShowMain();
    void ITrayEvents.OnIconMenu(int x, int y) => Guard("menu", () => _platform.ShowMenu(TrayMenu.Items, x, y));
    void ITrayEvents.OnBalloonShown() => _balloons.Shown();
    void ITrayEvents.OnBalloonGone() => _balloons.Gone();

    void ITrayEvents.OnBalloonClicked()
    {
        var (known, tag) = _balloons.Clicked();
        OpenForTag(known, tag);
    }

    public void Dispose()
    {
        if (!_exiting) Stop();
        StopWorker();
        foreach (var w in _watchers) w.Dispose();
        _ipc?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        (Window as IDisposable)?.Dispose();
    }
}

/// <summary>
/// Pause on battery, decided per job: on battery every job that runs or waits is paused (unless the user paused it,
/// resumed it on battery, or paused everything); back on AC power exactly the jobs paused for the battery resume, never
/// one the user paused, and none while everything is paused.
/// </summary>
public static class BatteryRule
{
    public static (IReadOnlyList<JobSnapshot> Pause, IReadOnlyList<Guid> Resume) Step(bool onBattery, bool pausedAll,
        IReadOnlyList<JobSnapshot> jobs, IReadOnlySet<Guid> batteryPaused, IReadOnlySet<Guid> userPaused, IReadOnlySet<Guid>? userResumed = null)
    {
        if (onBattery)
            return (pausedAll ? [] : jobs.Where(j => j.State is JobState.Running or JobState.Queued && !batteryPaused.Contains(j.Id)
                && !userPaused.Contains(j.Id) && userResumed?.Contains(j.Id) != true).ToList(), []);
        if (pausedAll) return ([], []); // the user's Pause all wins; Resume all resumes them
        return ([], batteryPaused.Where(id => !userPaused.Contains(id)).ToList());
    }
}

/// <summary>
/// The tray's bookkeeping for pause on battery: the jobs the battery paused (only these resume on AC power), the jobs
/// the user paused one by one (a queued job paused stays "queued", so the state cannot tell), and the jobs the user
/// resumed while on battery (not paused again until the PC has been on AC power). A job that ended is forgotten.
/// </summary>
public sealed class BatteryPauses
{
    private readonly HashSet<Guid> _battery = [];
    private readonly HashSet<Guid> _userPaused = [];
    private readonly HashSet<Guid> _userResumed = [];

    /// <summary>The jobs remembered.</summary>
    public int Count => _battery.Count + _userPaused.Count + _userResumed.Count;

    /// <summary>Some job waits for AC power.</summary>
    public bool AnyBatteryPaused => _battery.Count > 0;

    /// <summary>The user paused <paramref name="id"/>: it stays paused on AC power.</summary>
    public void Paused(Guid id)
    {
        _battery.Remove(id);
        _userResumed.Remove(id);
        _userPaused.Add(id);
    }

    /// <summary>The user resumed <paramref name="id"/>; on battery it is then left running.</summary>
    public void Resumed(Guid id, bool onBattery)
    {
        _battery.Remove(id);
        _userPaused.Remove(id);
        if (onBattery) _userResumed.Add(id);
    }

    /// <summary>The user resumed every job (<paramref name="jobs"/>: those not ended); on battery they are left running.</summary>
    public void ResumedAll(IEnumerable<Guid> jobs, bool onBattery)
    {
        _battery.Clear();
        _userPaused.Clear();
        if (onBattery) _userResumed.UnionWith(jobs);
    }

    /// <summary>One refresh: the jobs to pause and to resume, remembered; jobs that ended are forgotten first.</summary>
    public (IReadOnlyList<JobSnapshot> Pause, IReadOnlyList<Guid> Resume) Step(bool onBattery, bool pausedAll, IReadOnlyList<JobSnapshot> jobs)
    {
        var live = jobs.Where(j => j.IsActive).Select(j => j.Id).ToHashSet();
        _battery.IntersectWith(live);
        _userPaused.IntersectWith(live);
        _userResumed.IntersectWith(live);
        if (!onBattery) _userResumed.Clear();
        var (pause, resume) = BatteryRule.Step(onBattery, pausedAll, jobs, _battery, _userPaused, _userResumed);
        _battery.UnionWith(pause.Select(j => j.Id));
        _battery.ExceptWith(resume);
        return (pause, resume);
    }
}
