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

    public Action<string> Log { get; init; } = _ => { };
}

/// <summary>
/// The watchers of the watch folders: one per folder (a folder listed twice is watched once), each with its own
/// failure handling. A watcher that fails (its buffer overflowed in a burst, the network folder went away) is made again
/// after a pause that doubles with each failure in a row (<see cref="FirstRetry"/> up to <see cref="LongestRetry"/>);
/// errors before that pause ends cause one retry, and each folder's retry is its own. Once the watcher runs again,
/// the folder is listed and every file that is not in the listing taken when it last started, or differs from it, is
/// looked at again, whatever its times (a copy keeps the original's). The folder's state shows the last failure until
/// the watcher runs again. Call everything but the watchers' callbacks on the host's thread.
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

    private sealed class Folder(string key, WatchFolderConfig config)
    {
        public string Key { get; } = key;
        public WatchFolderConfig Config { get; set; } = config;
        public IDisposable? Watcher { get; set; }
        public int Generation { get; set; }
        public DateTime Started { get; set; }
        public Dictionary<string, (long Size, DateTime Mtime)>? Snapshot { get; set; }
        public bool Partial { get; set; }
        public DateTime SnapshotStarted { get; set; }
        public bool Listing { get; set; }
        public bool ListAgain { get; set; }
        public int Failures { get; set; }
        public IDisposable? Retry { get; set; }
    }

    private readonly WatchFolderEngine _engine;
    private readonly Func<OsmiumSettings> _settings;
    private readonly WatchHostParts _host;
    private readonly FolderWatcherFactory _factory;
    private readonly FolderLister _list;
    private readonly Func<string, (long Size, DateTime Mtime)?> _stat;
    private readonly Dictionary<string, Folder> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _twice = new(StringComparer.OrdinalIgnoreCase);
    private int _wakePosted;
    private bool _disposed;

    /// <param name="engine">Decides when the files settle.</param>
    /// <param name="settings">The settings in effect.</param>
    /// <param name="host">The host's thread, timers and clock.</param>
    /// <param name="factory">Starts a watcher (<see cref="FileSystemWatchers"/> by default).</param>
    /// <param name="list">Lists a folder (<see cref="ListFolder"/> by default).</param>
    /// <param name="stat">A file's size and time, or null when it is gone or may not be taken (<see cref="Eligible"/>).</param>
    public WatchFolderWatchers(WatchFolderEngine engine, Func<OsmiumSettings> settings, WatchHostParts host,
        FolderWatcherFactory? factory = null, FolderLister? list = null, Func<string, (long Size, DateTime Mtime)?>? stat = null)
    {
        _engine = engine;
        _settings = settings;
        _host = host;
        _factory = factory ?? FileSystemWatchers;
        _list = list ?? ListFolder;
        _stat = stat ?? Eligible;
    }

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
                if (!desired.TryAdd(key, f) && _twice.Add(key)) _host.Log($"watch folder {f.Path} is listed twice; it is watched once");
            }
        }
        foreach (var gone in _folders.Values.Where(f => !desired.ContainsKey(f.Key)).ToList()) Stop(gone);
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
        _host.StateChanged();
    }

    private void Stop(Folder f)
    {
        _folders.Remove(f.Key);
        f.Generation++;
        f.Retry?.Dispose();
        f.Retry = null;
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
        _host.Background(() =>
        {
            var snapshot = new Dictionary<string, (long Size, DateTime Mtime)>(StringComparer.OrdinalIgnoreCase);
            bool full = true;
            int looked = 0;
            try
            {
                foreach (var file in _list(cfg))
                {
                    if (snapshot.Count < SnapshotCapacity) snapshot[file.Path] = (file.Size, file.Mtime);
                    else full = false;
                    if (previous is not null && IsNew(file, previous, partial, since))
                    {
                        _engine.Touch(cfg, file.Path, file.Size, file.Mtime);
                        looked++;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                full = false;
                _host.Log($"watch folder {cfg.Path} could not be listed: {e.Message}");
            }
            _host.Post(() => Listed(f, snapshot, full, started, looked));
        });
    }

    private static bool IsNew(WatchedFile file, Dictionary<string, (long Size, DateTime Mtime)> previous, bool partial, DateTime since)
    {
        if (previous.TryGetValue(file.Path, out var was)) return was != (file.Size, file.Mtime);
        if (!partial) return true;
        // Not every file was remembered: one of its times tells whether it can be new.
        return (file.Ctime > file.Mtime ? file.Ctime : file.Mtime) >= since - TimeSpan.FromMinutes(1);
    }

    private void Listed(Folder f, Dictionary<string, (long Size, DateTime Mtime)> snapshot, bool full, DateTime started, int looked)
    {
        f.Listing = false;
        if (!Current(f)) return;
        f.Snapshot = snapshot;
        f.Partial = !full;
        f.SnapshotStarted = started;
        if (looked > 0) _host.Wake();
        if (f.ListAgain)
        {
            f.ListAgain = false;
            List(f);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        foreach (var f in _folders.Values.ToList()) Stop(f);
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

    /// <summary>The files of <paramref name="cfg"/>'s folder that <see cref="Eligible"/> takes; subfolders only when it
    /// includes them, and never a linked folder (a junction or symbolic link).</summary>
    public static IEnumerable<WatchedFile> ListFolder(WatchFolderConfig cfg)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = cfg.IncludeSubfolders, IgnoreInaccessible = true, AttributesToSkip = 0 };
        return new FileSystemEnumerable<WatchedFile>(cfg.Path,
            (ref FileSystemEntry e) => new WatchedFile(e.ToFullPath(), e.Length, e.LastWriteTimeUtc.UtcDateTime, e.CreationTimeUtc.UtcDateTime), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && (e.Attributes & NotTaken) == 0,
            ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
        };
    }
}
