using System.Text.Json;
using System.Text.Json.Serialization;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Watch;

/// <summary>A file version a watch folder handed to a job (its size, time, and the newer of its two times).</summary>
public sealed record WatchHandled(string Path, long Size, DateTime Mtime, DateTime Stamp);

/// <summary>What is known of one watch folder across runs: every file that arrived up to <see cref="Through"/> was
/// seen; <see cref="Handled"/> lists versions handled since (so a later look does not take them again), and
/// <see cref="Waiting"/> the files that were still settling when it was written.</summary>
public sealed class WatchFolderRecord
{
    public string Folder { get; set; } = "";
    public DateTime Through { get; set; }
    public List<WatchHandled> Handled { get; set; } = [];
    public List<string> Waiting { get; set; } = [];
}

[JsonSerializable(typeof(List<WatchFolderRecord>))]
internal sealed partial class WatchJson : JsonSerializerContext;

/// <summary>
/// The watch folders' records (<c>watch.json</c>, written atomically), read once when Osmium starts. The file is
/// user-writable: its size and every count are checked before use, and whatever it names is still subject to the
/// folder's rules (a path outside the folder is never taken). Thread-safe.
/// </summary>
public sealed class WatchRecords
{
    /// <summary>The largest records file read.</summary>
    public const long MaxFileBytes = 32L << 20;

    /// <summary>At most this many folders, and this many handled or waiting files per folder, are kept.</summary>
    public const int MaxFolders = 1000, MaxFiles = 50_000;

    private readonly string? _file;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, WatchFolderRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;
    private readonly object _writeLock = new();

    /// <param name="file">The records' file (<see cref="DefaultFile"/>); null keeps them in memory only.</param>
    /// <param name="log">Receives a line for each failure to read or write, and for each record set right.</param>
    /// <param name="clock">UTC now (a fake in tests).</param>
    public WatchRecords(string? file, Action<string>? log = null, Func<DateTime>? clock = null)
    {
        _file = file;
        _log = log;
        var now = (clock ?? (() => DateTime.UtcNow))();
        foreach (var r in Read())
        {
            if (_records.Count >= MaxFolders) break;
            string key;
            try { key = WatchFolderEngine.FolderKey(r.Folder); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            r.Folder = key;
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
            r.Handled = (r.Handled ?? []).Where(h => h is { Path.Length: > 0 }).TakeLast(MaxFiles).ToList();
            r.Waiting = (r.Waiting ?? []).Where(w => !string.IsNullOrEmpty(w)).TakeLast(MaxFiles).ToList();
            _records[key] = r;
        }
    }

    /// <summary>watch.json in Osmium's local folder.</summary>
    public static string DefaultFile => Path.Combine(AppPaths.Local, "watch.json");

    /// <summary>A copy of the record of the folder <paramref name="key"/> (<see cref="WatchFolderEngine.FolderKey"/>), or null.</summary>
    public WatchFolderRecord? Get(string key)
    {
        lock (_lock)
            return _records.TryGetValue(key, out var r)
                ? new WatchFolderRecord { Folder = r.Folder, Through = r.Through, Handled = [.. r.Handled], Waiting = [.. r.Waiting] }
                : null;
    }

    /// <summary>The folder starts to be recorded: everything that arrived up to <paramref name="through"/> was seen.</summary>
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

    /// <summary>A version of a file in the folder <paramref name="key"/> was handed to a job.</summary>
    public void Handled(string key, WatchHandled version)
    {
        lock (_lock)
        {
            if (!_records.TryGetValue(key, out var r)) return;
            r.Handled.RemoveAll(h => string.Equals(h.Path, version.Path, StringComparison.OrdinalIgnoreCase));
            r.Handled.Add(version);
            if (r.Handled.Count > MaxFiles) r.Handled.RemoveRange(0, r.Handled.Count - MaxFiles);
            _dirty = true;
        }
    }

    /// <summary>Everything that arrived in the folder up to <paramref name="through"/> was seen and nothing waits
    /// (<paramref name="waiting"/> empty); or the files in <paramref name="waiting"/> still settle, and the time stays.
    /// Handled versions no newer than the time less <paramref name="margin"/> are forgotten.</summary>
    public void Checkpoint(string key, DateTime through, IReadOnlyCollection<string> waiting, TimeSpan margin)
    {
        lock (_lock)
        {
            if (!_records.TryGetValue(key, out var r)) return;
            if (waiting.Count == 0 && through > r.Through) { r.Through = through; _dirty = true; }
            if (!r.Waiting.SequenceEqual(waiting, StringComparer.OrdinalIgnoreCase))
            {
                r.Waiting = waiting.Take(MaxFiles).ToList();
                _dirty = true;
            }
            _dirty |= r.Handled.RemoveAll(h => h.Stamp <= r.Through - margin) > 0;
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
                json = JsonSerializer.Serialize(_records.Values.ToList(), WatchJson.Default.ListWatchFolderRecord);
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

    private List<WatchFolderRecord> Read()
    {
        if (_file is null) return [];
        try
        {
            var info = new FileInfo(_file);
            if (!info.Exists) return [];
            if (info.Length > MaxFileBytes)
            {
                _log?.Invoke("watch.json is too large and was not read.");
                return [];
            }
            return (JsonSerializer.Deserialize(File.ReadAllText(_file), WatchJson.Default.ListWatchFolderRecord) ?? [])
                .Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Folder)).ToList();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log?.Invoke("watch.json could not be read: " + e.Message);
            return [];
        }
    }
}
