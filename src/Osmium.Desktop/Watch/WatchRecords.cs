using System.Text.Json;
using System.Text.Json.Serialization;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Watch;

/// <summary>A file version a watch folder handed to a job (its size, time, and when it was handed over or its time,
/// whichever is later).</summary>
public sealed record WatchHandled(string Path, long Size, DateTime Mtime, DateTime Stamp);

/// <summary>What is known of one watch folder across runs: every file that arrived in it up to <see cref="Through"/>
/// was seen.</summary>
public sealed class WatchFolderRecord
{
    public string Folder { get; set; } = "";
    public DateTime Through { get; set; }
}

/// <summary>The contents of <c>watch.json</c>: the folders' records, the file versions handed to jobs lately (so a later
/// look does not take them again, whichever folder looks), and the files that were still waiting to be taken.</summary>
public sealed class WatchState
{
    public List<WatchFolderRecord> Folders { get; set; } = [];
    public List<WatchHandled> Handled { get; set; } = [];
    public List<string> Waiting { get; set; } = [];
}

[JsonSerializable(typeof(WatchState))]
internal sealed partial class WatchJson : JsonSerializerContext;

/// <summary>
/// The watch folders' records (<c>watch.json</c>, written atomically), read once when Osmium starts. The file is
/// user-writable: its size and every count are checked before use, and whatever it names is still subject to the
/// folder's rules (a path outside the folders is never taken). Thread-safe.
/// </summary>
public sealed class WatchRecords
{
    /// <summary>The largest records file read.</summary>
    public const long MaxFileBytes = 32L << 20;

    /// <summary>At most this many folders, this many handled files and this many waiting files are kept.</summary>
    public const int MaxFolders = 1000, MaxFiles = 50_000;

    private readonly string? _file;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, WatchFolderRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WatchHandled> _handled = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _waiting = [];
    private bool _dirty;
    private readonly int _handledCap, _waitingCap;
    private readonly object _writeLock = new();

    /// <param name="file">The records' file (<see cref="DefaultFile"/>); null keeps them in memory only.</param>
    /// <param name="log">Receives a line for each failure to read or write, and for each record set right.</param>
    /// <param name="clock">UTC now (a fake in tests).</param>
    public WatchRecords(string? file, Action<string>? log = null, Func<DateTime>? clock = null) : this(file, log, clock, MaxFiles) { }

    /// <param name="handledCap">Tests: how many handled versions are kept.</param>
    /// <param name="waitingCap">Tests: how many waiting files are kept.</param>
    internal WatchRecords(string? file, Action<string>? log, Func<DateTime>? clock, int handledCap, int waitingCap = MaxFiles)
    {
        _handledCap = handledCap;
        _waitingCap = waitingCap;
        _file = file;
        _log = log;
        var now = (clock ?? (() => DateTime.UtcNow))();
        var state = Read();
        foreach (var r in state.Folders ?? [])
        {
            if (_records.Count >= MaxFolders) break;
            if (r is null || FullPath(r.Folder) is not { } key) continue;
            r.Folder = key = Path.TrimEndingDirectorySeparator(key);
            var through = DateTime.SpecifyKind(r.Through, DateTimeKind.Utc);
            if (through < DateTime.UnixEpoch)
            {
                // No usable time: the folder is treated as new (it takes only what arrives from now on).
                _log?.Invoke($"watch.json: {key} has no valid time; that folder starts afresh.");
                _dirty = true;
                continue;
            }
            if (through > now)
            {
                // A clock that was set ahead once must not stop the look at start-up until it is reached again.
                _log?.Invoke($"watch.json: the time of {key} is later than now; now is used.");
                through = now;
                _dirty = true;
            }
            r.Through = through;
            _records[key] = r;
        }
        foreach (var h in (state.Handled ?? []).TakeLast(handledCap))
        {
            if (h is null || FullPath(h.Path) is not { } path) continue;
            var stamp = DateTime.SpecifyKind(h.Stamp, DateTimeKind.Utc);
            _handled.Remove(path);
            _handled[path] = h with { Path = path, Mtime = DateTime.SpecifyKind(h.Mtime, DateTimeKind.Utc), Stamp = stamp > now ? now : stamp };
        }
        var waiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in (state.Waiting ?? []).TakeLast(waitingCap))
            if (FullPath(w) is { } path && waiting.Add(path)) _waiting.Add(path);
    }

    /// <summary>A full path as written in the file, or null when it is not one.</summary>
    private static string? FullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>watch.json in Osmium's local folder.</summary>
    public static string DefaultFile => Path.Combine(AppPaths.Local, "watch.json");

    /// <summary>A copy of the record of the folder <paramref name="key"/> (<see cref="WatchFolderEngine.FolderKey"/>), or null.</summary>
    public WatchFolderRecord? Get(string key)
    {
        lock (_lock)
            return _records.TryGetValue(key, out var r) ? new WatchFolderRecord { Folder = r.Folder, Through = r.Through } : null;
    }

    /// <summary>The files that were waiting to be taken when the records were last brought up to date.</summary>
    public IReadOnlyList<string> Waiting
    {
        get { lock (_lock) return [.. _waiting]; }
    }

    /// <summary>Whether that version of the file was handed to a job.</summary>
    public bool WasHandled(string path, long size, DateTime mtime)
    {
        lock (_lock)
            return _handled.TryGetValue(path, out var h) && h.Size == size && h.Mtime == mtime;
    }

    /// <summary>The folder starts to be recorded: everything that arrived up to <paramref name="through"/> was seen.
    /// Nothing changes when it has a record already.</summary>
    public void Begin(string key, DateTime through)
    {
        lock (_lock)
        {
            if (_records.ContainsKey(key) || _records.Count >= MaxFolders) return;
            _records[key] = new WatchFolderRecord { Folder = key, Through = through };
            _dirty = true;
        }
    }

    /// <summary>Only the folders <paramref name="keys"/> are watched: the others' records go (watching one again starts
    /// afresh).</summary>
    public void Keep(IEnumerable<string> keys)
    {
        var keep = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
        lock (_lock)
            foreach (var key in _records.Keys.Where(k => !keep.Contains(k)).ToList())
                _dirty |= _records.Remove(key);
    }

    /// <summary>A version of a file was handed to a job. The file keeps its place among the waiting files until the
    /// next <see cref="SetWaiting"/> (a newer version of it may still wait); a start-up that finds it listed there
    /// takes it only when its version differs.</summary>
    public void Handled(WatchHandled version)
    {
        lock (_lock)
        {
            _handled.Remove(version.Path);
            _handled[version.Path] = version;
            if (_handled.Count > _handledCap) Trim();
            _dirty = true;
        }
    }

    /// <summary>Too many handled versions: the oldest are forgotten, a twentieth of the kept number at a time, so this is
    /// rare. One a look at start-up could still find is logged: it may be taken again after a restart.</summary>
    private void Trim()
    {
        var oldest = _handled.Values.OrderBy(h => h.Stamp).Take(_handled.Count - _handledCap + Math.Max(1, _handledCap / 20)).ToList();
        int needed = 0;
        foreach (var h in oldest)
        {
            _handled.Remove(h.Path);
            for (var dir = Path.GetDirectoryName(h.Path); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
                if (_records.TryGetValue(Path.TrimEndingDirectorySeparator(dir), out var r) && h.Stamp > r.Through - WatchFolderWatchers.Margin)
                {
                    needed++;
                    break;
                }
        }
        if (needed > 0)
            _log?.Invoke($"watch.json: too many compressed files to remember; {needed} were forgotten before their folders were seen past them, and those files may be compressed a second time after a restart.");
    }

    /// <summary>The files that wait to be taken now: those listed already keep their place, in their order, and the
    /// others follow in ordinal order while there is room (at most <see cref="MaxFiles"/> are kept). Returns the files kept.</summary>
    public IReadOnlySet<string> SetWaiting(IEnumerable<string> waiting)
    {
        var live = new HashSet<string>(waiting, StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            var now = _waiting.Where(live.Contains).ToList();
            var kept = new HashSet<string>(now, StringComparer.OrdinalIgnoreCase);
            foreach (var path in live.Where(p => !kept.Contains(p)).OrderBy(p => p, StringComparer.Ordinal))
            {
                if (now.Count >= _waitingCap) break;
                if (kept.Add(path)) now.Add(path);
            }
            if (now.Count != _waiting.Count || !now.SequenceEqual(_waiting, StringComparer.OrdinalIgnoreCase))
            {
                _waiting = now;
                _dirty = true;
            }
            return kept;
        }
    }

    /// <summary>Everything that arrived in the folder <paramref name="key"/> up to <paramref name="through"/> was seen.</summary>
    public void Advance(string key, DateTime through)
    {
        lock (_lock)
            if (_records.TryGetValue(key, out var r) && through > r.Through) { r.Through = through; _dirty = true; }
    }

    /// <summary>Forgets the handled versions no look at start-up can find again: each folder that holds the file was seen
    /// in full past its time by <paramref name="margin"/>; for a file in no recorded folder, <paramref name="floor"/>
    /// (no folder recorded from now on can start before it) is. A file still listed as waiting keeps its handled version
    /// whatever the times: the offer of the waiting files at start must not take that version again.</summary>
    public void Forget(TimeSpan margin, DateTime floor)
    {
        lock (_lock)
        {
            var gone = new List<string>();
            var waiting = new HashSet<string>(_waiting, StringComparer.OrdinalIgnoreCase);
            foreach (var h in _handled.Values)
            {
                if (waiting.Contains(h.Path)) continue;
                var seen = floor;
                for (var dir = Path.GetDirectoryName(h.Path); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
                    if (_records.TryGetValue(Path.TrimEndingDirectorySeparator(dir), out var r) && r.Through < seen) seen = r.Through;
                if (h.Stamp <= seen - margin) gone.Add(h.Path);
            }
            foreach (var path in gone) _handled.Remove(path);
            _dirty |= gone.Count > 0;
        }
    }

    /// <summary>Tests: runs after a save took its copy of the records and before it writes it.</summary>
    internal Action? BeforeWrite { get; set; }

    /// <summary>Tests: runs when a save starts to wait for the one that writes.</summary>
    internal Action? BeforeLock { get; set; }

    /// <summary>Writes the records when they changed. Saves run one at a time: each takes its copy of the records
    /// only once the save before it has finished writing, so the file always ends with the newest records, and a save
    /// that waited writes what a failed one before it could not. With <paramref name="wait"/>, gives up (and logs it)
    /// when another save still writes after that long.</summary>
    public void Save(TimeSpan? wait = null)
    {
        if (_file is null) return;
        bool entered = false;
        try
        {
            BeforeLock?.Invoke();
            Monitor.TryEnter(_writeLock, wait ?? Timeout.InfiniteTimeSpan, ref entered);
            if (!entered)
            {
                _log?.Invoke("watch.json was not written: another save still runs.");
                return;
            }
            string json;
            lock (_lock)
            {
                if (!_dirty) return;
                _dirty = false;
                json = JsonSerializer.Serialize(new WatchState { Folders = [.. _records.Values], Handled = [.. _handled.Values.OrderBy(h => h.Stamp)], Waiting = [.. _waiting] },
                    WatchJson.Default.WatchState);
            }
            BeforeWrite?.Invoke();
            AtomicFile.WriteAllText(_file, json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            lock (_lock) _dirty = true;
            _log?.Invoke("watch.json could not be written: " + e.Message);
        }
        finally
        {
            if (entered) Monitor.Exit(_writeLock);
        }
    }

    private WatchState Read()
    {
        if (_file is null) return new();
        try
        {
            var info = new FileInfo(_file);
            if (!info.Exists) return new();
            if (info.Length > MaxFileBytes)
            {
                _log?.Invoke("watch.json is too large and was not read.");
                return new();
            }
            return JsonSerializer.Deserialize(File.ReadAllText(_file), WatchJson.Default.WatchState) ?? new();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log?.Invoke("watch.json could not be read: " + e.Message);
            return new();
        }
    }
}
