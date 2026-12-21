using System.IO.Enumeration;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Watch;

/// <summary>A file in a watch folder as listed: its full path, size and times (UTC).</summary>
public readonly record struct WatchedFile(string Path, long Size, DateTime Mtime, DateTime Ctime);

/// <summary>Starts watching <paramref name="folder"/>: <paramref name="changed"/> receives the full path of each file
/// created, changed or renamed in it, <paramref name="failed"/> the reason when the watcher fails (both on any thread).
/// Throws <see cref="IOException"/>, <see cref="ArgumentException"/> or <see cref="UnauthorizedAccessException"/> when
/// it cannot start.</summary>
public delegate IDisposable FolderWatcherFactory(WatchFolderConfig folder, Action<string> changed, Action<string> failed);

/// <summary>Lists the files a watch folder may take (not hidden, system or offline), below its subfolders when it
/// includes them; never through a link.</summary>
public delegate IEnumerable<WatchedFile> FolderLister(WatchFolderConfig folder);

/// <summary>What the watchers need from the process that runs them: its thread, timers and clock.</summary>
public sealed class WatchHostParts
{
    /// <summary>UTC now (a fake in tests).</summary>
    public required Func<DateTime> Clock { get; init; }

    /// <summary>Runs work on the host's thread, after the work already posted.</summary>
    public required Action<Action> Post { get; init; }

    /// <summary>Runs work once on the host's thread after a delay, unless disposed first.</summary>
    public required Func<TimeSpan, Action, IDisposable> After { get; init; }

    /// <summary>Runs file-system work away from the host's thread (tests run it at once).</summary>
    public Action<Action> Background { get; init; } = work => Task.Run(work);

    /// <summary>Files wait to settle: the host's refresh should run.</summary>
    public Action Wake { get; init; } = () => { };

    /// <summary>A folder's state may have changed (watching, not watching and why).</summary>
    public Action StateChanged { get; init; } = () => { };

    /// <summary>Problems worth a line in the log, each naming its folder (the tray writes them as warnings).</summary>
    public Action<string> Log { get; init; } = _ => { };
}

/// <summary>
/// The watchers of the watch folders: one per folder (a folder listed twice is watched once), each with its own
/// failure handling. A watcher that fails (its buffer overflowed in a burst, the network folder went away) is made again
/// after a pause that doubles with each failure in a row (<see cref="FirstRetry"/> up to <see cref="LongestRetry"/>);
/// errors before that pause ends cause one retry, and each folder's retry is its own. Once the watcher runs again,
/// the folder is listed and every file that is not in the listing taken when it last started, or differs from it, is
/// looked at again, whatever its times (a copy keeps the original's). The folder's state shows the last failure until
/// the watcher runs again.
/// <para>Files that arrive while Osmium is closed are found by one look at each folder when its watcher first starts:
/// with <see cref="WatchRecords"/>, a file is taken when either of its times is newer than the moment up to which the
/// folder was last seen in full (less <see cref="Margin"/>), and never when that version was handled already. A file
/// moved in from the same drive keeps both its times and is not found this way. A folder seen for the first time takes
/// nothing that is already there.</para>
/// <para>The files that were still waiting when Osmium stopped are each offered, once its watcher runs, to the folder
/// that holds them now (the most specific one that is on), whichever folder held them before; one that is gone, or that
/// no folder that is on holds, is dropped. A folder is recorded as seen past a moment only while none of the files below
/// it waits unlisted (more files wait than the records keep).</para>
/// Call everything but the watchers' callbacks on the host's thread.
/// </summary>
public sealed class WatchFolderWatchers : IDisposable
{
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(5);

    /// <summary>A watcher that ran this long without failing starts its back-off again from <see cref="FirstRetry"/>.</summary>
    public static readonly TimeSpan Stable = TimeSpan.FromMinutes(2);

    /// <summary>At most this many files of a folder are remembered from a listing; beyond them, a file counts as new
    /// after a failure when one of its times is no older than the watcher's start.</summary>
    public const int SnapshotCapacity = 50_000;

    /// <summary>How often the folders' records are brought up to date while they are watched.</summary>
    public static readonly TimeSpan CheckpointEvery = TimeSpan.FromSeconds(30);

    /// <summary>A file this much older than the recorded time is still looked at when Osmium starts (events that were
    /// on their way when it stopped, and clocks that differ slightly).</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromSeconds(10);

    /// <summary>How long stopping waits for a save of the records that still runs.</summary>
    public static readonly TimeSpan SaveWait = TimeSpan.FromSeconds(5);

    private sealed class Folder(string key, WatchFolderConfig config)
    {
        public string Key { get; } = key;
        public WatchFolderConfig Config { get; set; } = config;
        public IDisposable? Watcher { get; set; }
        public int Generation { get; set; }
        public DateTime Started { get; set; }
        /// <summary>When its watcher first started: a look still running may start the folder's record at that time.</summary>
        public DateTime FirstStarted { get; set; }
        public Dictionary<string, (long Size, DateTime Mtime)>? Snapshot { get; set; }
        public bool Partial { get; set; }
        public DateTime SnapshotStarted { get; set; }
        public bool Listing { get; set; }
        public bool ListAgain { get; set; }
        public int Failures { get; set; }
        public IDisposable? Retry { get; set; }
        public bool ListFailed { get; set; }
        public int ListFailures { get; set; }
        /// <summary>Files dropped as gone while a listing ran: removed from the listing kept when it ends (a running
        /// listing reads the previous one, so neither is changed meanwhile).</summary>
        public HashSet<string> VanishedWhileListing { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IDisposable? Relist { get; set; }
    }

    private readonly WatchFolderEngine _engine;
    private readonly Func<OsmiumSettings> _settings;
    private readonly WatchHostParts _host;
    private readonly FolderWatcherFactory _factory;
    private readonly FolderLister _list;
    private readonly Func<string, (long Size, DateTime Mtime)?> _stat;
    private readonly Dictionary<string, Folder> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _twice = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _notWatched = new(StringComparer.OrdinalIgnoreCase);
    private readonly WatchRecords? _records;
    // Files that were waiting when Osmium last stopped and are not offered to their folder yet, and those being offered.
    private readonly HashSet<string> _carried = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _offered = new(StringComparer.OrdinalIgnoreCase);
    private IDisposable? _checkpoint, _saveSoon;
    private int _wakePosted;
    private bool _ticking;
    private bool _disposed;

    /// <param name="engine">Decides when the files settle.</param>
    /// <param name="settings">The settings in effect.</param>
    /// <param name="host">The host's thread, timers and clock.</param>
    /// <param name="factory">Starts a watcher (<see cref="FileSystemWatchers"/> by default).</param>
    /// <param name="list">Lists a folder (<see cref="ListFolder"/> by default).</param>
    /// <param name="stat">A file's size and time, or null when it is gone or may not be taken (<see cref="Eligible"/>).</param>
    /// <param name="records">What is known of the folders across runs; null: nothing that arrived while Osmium was
    /// closed is looked for.</param>
    public WatchFolderWatchers(WatchFolderEngine engine, Func<OsmiumSettings> settings, WatchHostParts host,
        FolderWatcherFactory? factory = null, FolderLister? list = null, Func<string, (long Size, DateTime Mtime)?>? stat = null,
        WatchRecords? records = null)
    {
        _records = records;
        _engine = engine;
        _settings = settings;
        _host = host;
        _factory = factory ?? FileSystemWatchers;
        _list = list ?? ListFolder;
        _stat = stat ?? Eligible;
        if (records is not null) _carried.UnionWith(records.Waiting);
        _engine.Vanished += OnVanished;
    }

    /// <summary>A file that waited is gone (any thread): should it come back unchanged while its event is lost, the
    /// next listing after a failure counts it as new.</summary>
    private void OnVanished(string path) => _host.Post(() =>
    {
        // The listing names files by their full paths; an event may have used another spelling.
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return; }
        foreach (var f in _folders.Values)
        {
            if (!WatchFolderEngine.IsBelow(full, f.Key)) continue;
            if (f.Listing) f.VanishedWhileListing.Add(full);
            else f.Snapshot?.Remove(full);
        }
    });

    /// <summary>How many folders have a running watcher.</summary>
    public int Running => _folders.Values.Count(f => f.Watcher is not null);

    /// <summary>Makes the watchers match the settings: a watcher starts for each folder that is on, and stops for each
    /// that is off or gone. A running watcher is kept when only the folder's options changed (they are read when an event
    /// arrives and when the file settles); it is made again when "include subfolders" changed.</summary>
    public void Apply()
    {
        if (_disposed) return;
        var s = _settings();
        var desired = new Dictionary<string, WatchFolderConfig>(StringComparer.OrdinalIgnoreCase);
        if (s.Watch.Enabled && !s.Security.EncryptByDefault)
        {
            foreach (var f in s.Watch.Folders)
            {
                if (!f.Enabled || string.IsNullOrWhiteSpace(f.Path)) continue;
                string key;
                try { key = WatchFolderEngine.FolderKey(f.Path); }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    _engine.ReportError(f.Path, e.Message);
                    continue;
                }
                if (WatchFolderEngine.NotWatchable(f.Path) is { } why)
                {
                    // Its state shows why; the log says it once.
                    _engine.ReportError(f.Path, why);
                    if (_notWatched.Add(key)) _host.Log($"watch folder {f.Path} is not watched: {why}");
                    continue;
                }
                if (!desired.TryAdd(key, f) && _twice.Add(key)) _host.Log($"watch folder {f.Path} is listed twice; it is watched once");
            }
        }
        foreach (var gone in _folders.Values.Where(f => !desired.ContainsKey(f.Key)).ToList()) Stop(gone);
        // A file left waiting by the last run that no folder that is on holds now is not taken.
        _carried.RemoveWhere(p => OwnerKey(s, p) is not { } owner || !desired.ContainsKey(owner));
        // A folder that is not watched is forgotten: watching it again takes only what arrives from then on.
        _records?.Keep(desired.Keys);
        _checkpoint ??= _records is null ? null : _host.After(CheckpointEvery, CheckpointTick);
        foreach (var (key, cfg) in desired)
        {
            if (_folders.TryGetValue(key, out var f))
            {
                bool reshape = f.Config.IncludeSubfolders != cfg.IncludeSubfolders;
                f.Config = cfg;
                if (!reshape) continue;
                Stop(f);
            }
            f = new Folder(key, cfg);
            _folders[key] = f;
            Start(f);
        }
        Offer();
        _host.StateChanged();
    }

    /// <summary>The folder that takes <paramref name="path"/> now (<see cref="WatchFolderEngine.FolderKey"/>): the most
    /// specific configured one, when it and watching are on; otherwise null.</summary>
    private static string? OwnerKey(OsmiumSettings s, string path)
    {
        if (!s.Watch.Enabled || s.Security.EncryptByDefault) return null;
        try { return WatchFolderEngine.MostSpecific(s.Watch.Folders, path) is { Enabled: true } owner ? WatchFolderEngine.FolderKey(owner.Path) : null; }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>Offers each folder whose watcher runs the files it holds that the last run left waiting.</summary>
    private void Offer()
    {
        if (_carried.Count == 0 || _disposed) return;
        var s = _settings();
        var byFolder = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in _carried)
        {
            if (_offered.Contains(path) || OwnerKey(s, path) is not { } owner || !_folders.TryGetValue(owner, out var f) || f.Watcher is null) continue;
            if (!byFolder.TryGetValue(owner, out var mine)) byFolder[owner] = mine = [];
            mine.Add(path);
        }
        foreach (var (key, mine) in byFolder) Offer(_folders[key], mine);
    }

    /// <summary>Offers <paramref name="f"/> the files <paramref name="mine"/>: each that is still there, and whose version
    /// was not handled, waits to settle under the folder's rules.</summary>
    private void Offer(Folder f, List<string> mine)
    {
        _offered.UnionWith(mine);
        var cfg = f.Config;
        var records = _records;
        _host.Background(() =>
        {
            var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var away = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in mine)
            {
                if (_stat(path) is not { } st)
                {
                    // Not found: gone, unless the folder cannot be reached now; then it is offered again later.
                    (_engine.CanReach(cfg) ? gone : away).Add(path);
                    continue;
                }
                if (records?.WasHandled(path, st.Size, st.Mtime) == true) { gone.Add(path); continue; }
                _engine.Touch(cfg, path, st.Size, st.Mtime);
            }
            // Until now the files were listed as waiting by the records; from now on the engine lists those it took.
            _host.Post(() => Offered(f, mine, gone, away));
        });
    }

    private void Offered(Folder f, List<string> offered, HashSet<string> gone, HashSet<string> away)
    {
        var s = _settings();
        bool again = false;
        foreach (var path in offered)
        {
            _offered.Remove(path);
            if (away.Contains(path)) continue; // still carried: offered when the folder's watcher starts again
            if (!gone.Contains(path) && !_engine.Holds(path) && OwnerKey(s, path) is { } owner
                && !string.Equals(owner, f.Key, StringComparison.OrdinalIgnoreCase))
            {
                // Another folder holds it now (one was added or removed meanwhile): it is offered to that one.
                again = true;
                continue;
            }
            _carried.Remove(path);
        }
        if (again) Offer();
        if (offered.Count > gone.Count + away.Count) _host.Wake();
    }

    private void Stop(Folder f)
    {
        _folders.Remove(f.Key);
        f.Generation++;
        f.VanishedWhileListing.Clear();
        f.Retry?.Dispose();
        f.Retry = null;
        f.Relist?.Dispose();
        f.Relist = null;
        f.Watcher?.Dispose();
        f.Watcher = null;
        _engine.ReportError(f.Config.Path, null);
    }

    private bool Current(Folder f) => !_disposed && _folders.TryGetValue(f.Key, out var now) && ReferenceEquals(now, f);

    private void Start(Folder f)
    {
        if (!Directory.Exists(f.Config.Path))
        {
            // Shown as "Folder not found"; looked for again with the same back-off (a drive or share may come back).
            ScheduleRetry(f);
            return;
        }
        int generation = ++f.Generation;
        string key = f.Key;
        try
        {
            f.Watcher = _factory(f.Config, path => OnChanged(f, path),
                why => _host.Post(() => OnFailed(key, generation, why)));
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            _engine.ReportError(f.Config.Path, e.Message);
            _host.Log($"watch folder {f.Config.Path}: {e.Message}");
            ScheduleRetry(f);
            return;
        }
        f.Started = _host.Clock();
        if (f.FirstStarted == default) f.FirstStarted = f.Started;
        _engine.ReportError(f.Config.Path, null);
        List(f);
    }

    /// <summary>A watcher's event (any thread).</summary>
    private void OnChanged(Folder f, string path)
    {
        if (_stat(path) is not { } st) return;
        _engine.Touch(f.Config, path, st.Size, st.Mtime);
        if (Interlocked.Exchange(ref _wakePosted, 1) == 0)
            _host.Post(() => { Volatile.Write(ref _wakePosted, 0); _host.Wake(); });
    }

    private void OnFailed(string key, int generation, string why)
    {
        if (_disposed || !_folders.TryGetValue(key, out var f) || f.Generation != generation || f.Watcher is null) return;
        _host.Log($"watch folder {f.Config.Path}: {why}");
        _engine.ReportError(f.Config.Path, why);
        f.Watcher.Dispose();
        f.Watcher = null;
        if (_host.Clock() - f.Started >= Stable) f.Failures = 0;
        ScheduleRetry(f);
        _host.StateChanged();
    }

    /// <summary>The next attempt to watch <paramref name="f"/>, unless one is already waiting (it covers every failure
    /// until it runs).</summary>
    private void ScheduleRetry(Folder f)
    {
        if (f.Retry is not null) return;
        var delay = RetryDelay(f.Failures);
        f.Failures++;
        f.Retry = _host.After(delay, () =>
        {
            f.Retry = null;
            if (!Current(f)) return;
            Start(f);
            Offer();
            _host.StateChanged();
        });
    }

    /// <summary>The pause before attempt <paramref name="failures"/> + 1: doubling from <see cref="FirstRetry"/>, at most
    /// <see cref="LongestRetry"/>.</summary>
    public static TimeSpan RetryDelay(int failures)
    {
        double seconds = FirstRetry.TotalSeconds * Math.Pow(2, Math.Min(failures, 20));
        return TimeSpan.FromSeconds(Math.Min(seconds, LongestRetry.TotalSeconds));
    }

    /// <summary>Lists the folder away from the host's thread. The first listing is what the folder held when it started
    /// to be watched; a later one (after a failure) looks again at every file that is not in the previous listing or
    /// differs from it, and becomes the new previous listing.</summary>
    private void List(Folder f)
    {
        if (f.Listing) { f.ListAgain = true; return; }
        f.Listing = true;
        var previous = f.Snapshot;
        bool partial = f.Partial;
        var since = f.SnapshotStarted;
        var started = f.Started;
        var cfg = f.Config;
        // The first look at a folder in this run finds what arrived while Osmium was closed.
        var record = previous is null ? _records?.Get(f.Key) : null;
        var records = _records;
        _host.Background(() =>
        {
            var snapshot = new Dictionary<string, (long Size, DateTime Mtime)>(StringComparer.OrdinalIgnoreCase);
            bool full = true, failed = true;
            int looked = 0;
            try
            {
                foreach (var file in _list(cfg))
                {
                    if (snapshot.Count < SnapshotCapacity) snapshot[file.Path] = (file.Size, file.Mtime);
                    else full = false;
                    if (previous is not null ? IsNew(file, previous, partial, since) : record is not null && Arrived(file, record, records!))
                    {
                        _engine.Touch(cfg, file.Path, file.Size, file.Mtime);
                        looked++;
                    }
                }
                failed = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _host.Log($"watch folder {cfg.Path} could not be listed: {e.Message}");
            }
            catch (Exception e)
            {
                // Not an error a listing expects; it still ends the look as failed, so the folder is looked at again.
                _host.Log($"watch folder {cfg.Path} could not be listed, an unexpected error: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                // Whatever happened, the look has ended (one that did not reach every file counts as failed).
                _host.Post(() => Listed(f, snapshot, full, failed, started, looked));
            }
        });
    }

    private static bool IsNew(WatchedFile file, Dictionary<string, (long Size, DateTime Mtime)> previous, bool partial, DateTime since)
    {
        if (previous.TryGetValue(file.Path, out var was)) return was != (file.Size, file.Mtime);
        if (!partial) return true;
        // Not every file was remembered: one of its times tells whether it can be new.
        return (file.Ctime > file.Mtime ? file.Ctime : file.Mtime) >= since - TimeSpan.FromMinutes(1);
    }

    /// <summary>Whether a file found when the folder is first looked at in this run arrived while Osmium was closed.</summary>
    private static bool Arrived(WatchedFile file, WatchFolderRecord record, WatchRecords records) =>
        Stamp(file.Mtime, file.Ctime) > record.Through - Margin && !records.WasHandled(file.Path, file.Size, file.Mtime);

    private static DateTime Stamp(DateTime mtime, DateTime ctime) => ctime > mtime ? ctime : mtime;

    private void Listed(Folder f, Dictionary<string, (long Size, DateTime Mtime)> snapshot, bool full, bool failed, DateTime started, int looked)
    {
        f.Listing = false;
        var vanished = f.VanishedWhileListing.ToList();
        f.VanishedWhileListing.Clear();
        if (!Current(f)) return;
        if (looked > 0) _host.Wake();
        if (failed)
        {
            // The look did not reach every file: the previous listing (none, for the first look, so the records are
            // read again) stays, the records are not moved on, and the folder is looked at again after a pause. A folder
            // without a record starts one: what arrives from now on is found at the next start.
            if (f.Snapshot is null) _records?.Begin(f.Key, started);
            f.ListFailed = true;
            f.Relist ??= _host.After(RetryDelay(f.ListFailures++), () =>
            {
                f.Relist = null;
                if (Current(f) && f.Watcher is not null) List(f);
            });
        }
        else
        {
            f.ListFailed = false;
            f.ListFailures = 0;
            _records?.Begin(f.Key, started);
            f.Snapshot = snapshot;
            f.Partial = !full;
            f.SnapshotStarted = started;
        }
        foreach (var path in vanished) f.Snapshot?.Remove(path);
        if (f.ListAgain)
        {
            f.ListAgain = false;
            List(f);
        }
    }

    /// <summary>Whether a look at the waiting files runs (<see cref="Tick"/>).</summary>
    public bool Ticking => _ticking;

    /// <summary>Looks at the files that wait to settle away from the host's thread (their size, time and whether another
    /// program writes them), then hands each one ready to <paramref name="take"/> on the host's thread. A file is recorded
    /// as handled only once <paramref name="take"/> returned for it; one that throws waits a whole settle time again,
    /// and the others are still taken. Until then a file counts as waiting, also when Osmium stops meanwhile. While a
    /// look runs, another is not started.</summary>
    public void Tick(Action<WatchFolderConfig, string> take)
    {
        if (_ticking || _disposed || _engine.PendingCount == 0) return;
        _ticking = true;
        _host.Background(() =>
        {
            List<(WatchFolderConfig Config, string Path)> taken = [];
            try { taken = _engine.Tick(_stat, hold: true); }
            finally { _host.Post(() => Take(taken, take)); }
        });
    }

    private void Take(List<(WatchFolderConfig Config, string Path)> taken, Action<WatchFolderConfig, string> take)
    {
        _ticking = false;
        if (_disposed) return; // the files stay held: the records list them as waiting
        var s = _settings();
        bool released = false;
        foreach (var (held, path) in taken)
        {
            // The settings may have changed since the file was held: it is taken only by the folder that holds it now,
            // with that folder's options now.
            var cfg = OwnerKey(s, path) is { } owner && _folders.TryGetValue(owner, out var f) && _engine.Accepts(f.Config, path) ? f.Config : null;
            if (cfg is null || !string.Equals(WatchFolderEngine.FolderKey(cfg.Path), WatchFolderEngine.FolderKey(held.Path), StringComparison.OrdinalIgnoreCase))
            {
                _engine.Release(path);
                released = true;
                continue;
            }
            try { take(cfg, path); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Each failure doubles the wait, so this line is written less and less often.
                int failures = _engine.Untake(path);
                _host.Log($"watch folder {cfg.Path}: no job could be made for {Path.GetFileName(path)} ({e.Message}); it is tried again "
                    + $"in {WatchFolderEngine.JobRetryOf(cfg, failures).TotalMinutes:0.#} min");
                continue;
            }
            if (_engine.Took(path) is { } version) Handled(cfg, path, version);
        }
        if (released) _host.Wake();
    }

    /// <summary>A job was made for that version of a file: it is recorded as handled, so that the next start does not
    /// take it again.</summary>
    private void Handled(WatchFolderConfig cfg, string path, (long Size, DateTime Mtime) version)
    {
        if (_records is null) return;
        var now = _host.Clock();
        _records.Handled(new WatchHandled(path, version.Size, version.Mtime, version.Mtime > now ? version.Mtime : now));
        _carried.Remove(path);
        _saveSoon ??= _host.After(TimeSpan.FromSeconds(1), () =>
        {
            _saveSoon = null;
            var records = _records;
            records.SetWaiting(Waiting());
            _host.Background(() => records.Save());
        });
    }

    /// <summary>Every file that waits: those held by the engine, and those the last run left that are not offered yet.</summary>
    private List<string> Waiting() => _engine.AllPending().Concat(_carried).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private void CheckpointTick()
    {
        _checkpoint = null;
        if (_disposed) return;
        Checkpoint();
        var records = _records!;
        _host.Background(() => records.Save());
        Offer(); // waiting files of a folder that was away are tried again
        _checkpoint = _host.After(CheckpointEvery, CheckpointTick);
    }

    /// <summary>Brings the records up to date: every file that waits is listed, whichever folder holds it; a folder
    /// that is watched without a failure since its last look, and below which no waiting file was left out of the list,
    /// was seen in full up to now;
    /// and handled versions no look at start-up can find again are forgotten.</summary>
    private void Checkpoint()
    {
        if (_records is null) return;
        var now = _host.Clock();
        var waiting = Waiting();
        var kept = _records.SetWaiting(waiting);
        // The waiting files are offered again at the next start whatever their times; only those the records could not
        // keep hold a folder's time back.
        var below = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in waiting.Where(p => !kept.Contains(p)))
            for (var dir = Path.GetDirectoryName(path); !string.IsNullOrEmpty(dir) && below.Add(Path.TrimEndingDirectorySeparator(dir));)
                dir = Path.GetDirectoryName(dir);
        var floor = now;
        foreach (var f in _folders.Values)
        {
            if (_records.Get(f.Key) is null)
            {
                // A look at it may still start its record at the time its watcher first started.
                if (f.FirstStarted != default && f.FirstStarted < floor) floor = f.FirstStarted;
                continue;
            }
            // Not looked at in full in this run yet (missing, still listing, or the look failed): what the last run
            // recorded stays as it is.
            if (f.Snapshot is null) continue;
            bool whole = f.Watcher is not null && f.Retry is null && !f.Listing && !f.ListFailed;
            if (whole && !below.Contains(f.Key)) _records.Advance(f.Key, now);
        }
        _records.Forget(Margin, floor);
    }

    /// <summary>Stops the watchers; the records are brought up to date and written.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        Checkpoint();
        _records?.Save(SaveWait); // after any save still running
        _checkpoint?.Dispose();
        _saveSoon?.Dispose();
        foreach (var f in _folders.Values.ToList()) Stop(f);
        _engine.Vanished -= OnVanished;
        _disposed = true;
    }

    // ------------------------------------------------------------------ the file system

    /// <summary>A <see cref="FileSystemWatcher"/> for <paramref name="cfg"/>'s folder.</summary>
    public static IDisposable FileSystemWatchers(WatchFolderConfig cfg, Action<string> changed, Action<string> failed)
    {
        var fsw = new FileSystemWatcher(cfg.Path)
        {
            IncludeSubdirectories = cfg.IncludeSubfolders,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.Attributes,
        };
        fsw.Created += (_, e) => changed(e.FullPath);
        fsw.Changed += (_, e) => changed(e.FullPath);
        fsw.Renamed += (_, e) => changed(e.FullPath);
        fsw.Error += (_, e) => failed(e.GetException().Message);
        try { fsw.EnableRaisingEvents = true; }
        catch { fsw.Dispose(); throw; }
        return fsw;
    }

    private const FileAttributes NotTaken = FileAttributes.Hidden | FileAttributes.System | FileAttributes.Offline;

    /// <summary>The one rule for which files a watch folder takes, when an event arrives and when it settles: it exists
    /// and is not hidden, system or offline (a cloud placeholder).</summary>
    public static (long Size, DateTime Mtime)? Eligible(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || (fi.Attributes & NotTaken) != 0) return null;
            return (fi.Length, fi.LastWriteTimeUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private const FileAttributes HiddenSystem = FileAttributes.Hidden | FileAttributes.System;

    /// <summary>The files of <paramref name="cfg"/>'s folder that <see cref="Eligible"/> takes; subfolders only when it
    /// includes them, and never a linked folder (a junction or symbolic link) or one that is both hidden and a system
    /// folder (such as a drive's Recycle Bin).</summary>
    public static IEnumerable<WatchedFile> ListFolder(WatchFolderConfig cfg)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = cfg.IncludeSubfolders, IgnoreInaccessible = true, AttributesToSkip = 0 };
        return new FileSystemEnumerable<WatchedFile>(cfg.Path,
            (ref FileSystemEntry e) => new WatchedFile(e.ToFullPath(), e.Length, e.LastWriteTimeUtc.UtcDateTime, e.CreationTimeUtc.UtcDateTime), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && (e.Attributes & NotTaken) == 0,
            ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0
                && (e.Attributes & HiddenSystem) != HiddenSystem,
        };
    }
}
