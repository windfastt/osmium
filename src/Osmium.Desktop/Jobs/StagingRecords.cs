using System.Text.Json;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Jobs;

/// <summary>An Extract here job's staging folder, recorded before the folder is created and removed once its files
/// have been moved to their place.</summary>
public sealed record StagingRecord(string Id, string Staging, string Archive, string Destination, Guid Job, DateTime CreatedUtc);

/// <summary>A record whose staging folder still holds files after Osmium stopped: how many and how large.</summary>
public sealed record StagingPending(StagingRecord Record, int Files, long Bytes);

/// <summary>
/// The records of unfinished Extract here folders, in <c>staging.json</c> (written atomically). After a crash, a kill
/// or a power loss, <see cref="Pending"/> lists the folders that still hold files; <see cref="Finish"/> moves them where
/// Extract here puts them, <see cref="Leave"/> keeps them where they are. The file is user-writable, so every record is
/// checked before anything is moved or deleted: the staging folder must be a direct child of the record's destination,
/// named ".osmium-extract-" and six hex digits, an ordinary folder (no junction or link), and inside the destination
/// by a whole-path comparison. A record that fails is dropped and logged; nothing is moved. Thread-safe.
/// </summary>
public sealed class StagingRecords
{
    private readonly string _file;
    private readonly Action<string>? _log;
    private readonly object _lock = new();
    private readonly HashSet<string> _live = new(StringComparer.Ordinal);

    /// <param name="file">The records' file (<see cref="DefaultFile"/>).</param>
    /// <param name="log">Receives a line for each dropped record and each failure.</param>
    public StagingRecords(string file, Action<string>? log = null)
    {
        _file = file;
        _log = log;
    }

    /// <summary>staging.json in Osmium's local folder.</summary>
    public static string DefaultFile => Path.Combine(AppPaths.Local, "staging.json");

    /// <summary>Raised after a record was added, finished, left or dropped.</summary>
    public event Action? Changed;

    /// <summary>Records a staging folder before it is created; the job that adds it is running (its record is not
    /// pending until this process ends or <see cref="Remove"/> is called).</summary>
    public StagingRecord Add(string staging, string archive, string destination, Guid job)
    {
        var r = new StagingRecord(Guid.NewGuid().ToString("N"), Path.GetFullPath(staging), Path.GetFullPath(archive),
            Path.GetFullPath(destination), job, DateTime.UtcNow);
        lock (_lock)
        {
            var all = Read();
            all.Add(r);
            Write(all);
            _live.Add(r.Id);
        }
        Changed?.Invoke();
        return r;
    }

    /// <summary>Removes a record (its job finished its folder).</summary>
    public void Remove(StagingRecord r)
    {
        lock (_lock)
        {
            _live.Remove(r.Id);
            var all = Read();
            if (all.RemoveAll(x => x.Id == r.Id) > 0) Write(all);
        }
        Changed?.Invoke();
    }

    /// <summary>The records whose staging folder still exists and holds at least one file, with the files' count and
    /// size; records of jobs running in this process are not listed. Records whose folder is gone or empty are
    /// dropped (an empty folder is removed; nothing else is ever deleted), and so are records that fail the checks.</summary>
    public IReadOnlyList<StagingPending> Pending()
    {
        var pending = new List<StagingPending>();
        bool changed = false;
        lock (_lock)
        {
            var all = Read();
            var keep = new List<StagingRecord>();
            foreach (var r in all)
            {
                if (_live.Contains(r.Id)) { keep.Add(r); continue; }
                if (Problem(r) is { } why)
                {
                    _log?.Invoke($"staging record dropped ({why}): {r.Staging}");
                    changed = true;
                    continue;
                }
                if (!Directory.Exists(r.Staging)) { changed = true; continue; }
                var (files, bytes) = Count(r.Staging);
                if (files == 0)
                {
                    try { Directory.Delete(r.Staging, recursive: false); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    changed = true;
                    continue;
                }
                keep.Add(r);
                pending.Add(new StagingPending(r, files, bytes));
            }
            if (changed) Write(keep);
        }
        if (changed) Changed?.Invoke();
        return pending;
    }

    /// <summary>Applies <see cref="ExtractTarget"/> to what the record's folder holds and removes the record; the final
    /// path. Null when the record fails the checks or its folder is gone (the record is dropped and nothing moves).</summary>
    public string? Finish(StagingRecord r) => Decide(r, finish: true);

    /// <summary>Removes the record and keeps every file where it is; the staging folder's path, or null when the record
    /// fails the checks.</summary>
    public string? Leave(StagingRecord r) => Decide(r, finish: false);

    private string? Decide(StagingRecord r, bool finish)
    {
        string? result = null;
        lock (_lock)
        {
            var all = Read();
            var stored = all.FirstOrDefault(x => x.Id == r.Id);
            if (stored is null) return null;
            // The stored record decides, never the caller's copy.
            if (Problem(stored) is { } why) _log?.Invoke($"staging record dropped ({why}): {stored.Staging}");
            else if (Directory.Exists(stored.Staging))
            {
                if (!finish) result = stored.Staging;
                else
                {
                    try { result = ExtractTarget.Finish(stored.Staging, stored.Destination, stored.Archive).Target; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        _log?.Invoke($"the extracted files could not be moved, so they stay in {stored.Staging}: {e.Message}");
                        return null; // the record stays
                    }
                }
            }
            all.RemoveAll(x => x.Id == r.Id);
            Write(all);
        }
        Changed?.Invoke();
        return result;
    }

    /// <summary>Why a record may not be acted on, or null when it passes every check.</summary>
    public static string? Problem(StagingRecord r)
    {
        if (string.IsNullOrWhiteSpace(r.Staging) || string.IsNullOrWhiteSpace(r.Destination) || string.IsNullOrWhiteSpace(r.Archive)) return "incomplete";
        if (!Path.IsPathFullyQualified(r.Staging) || !Path.IsPathFullyQualified(r.Destination)) return "not a full path";
        string staging = Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Staging));
        string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Destination));
        if (!ExtractTarget.IsStagingName(Path.GetFileName(staging))) return "not a staging folder's name";
        if (!IsInside(staging, destination)) return "not inside its destination";
        if (!string.Equals(Path.GetDirectoryName(staging), destination, StringComparison.OrdinalIgnoreCase)) return "not directly inside its destination";
        if (Directory.Exists(staging) && IsLink(staging)) return "a link, not a folder";
        return null;
    }

    /// <summary>Whether <paramref name="path"/> lies inside <paramref name="folder"/>: the folder followed by a separator
    /// starts the path (never a bare prefix, so "D:\x-y" is not inside "D:\x").</summary>
    public static bool IsInside(string path, string folder)
    {
        string p = Path.GetFullPath(path), f = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return p.Length > f.Length && p.StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLink(string path)
    {
        var info = new DirectoryInfo(path);
        return info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    private static (int Files, long Bytes) Count(string folder)
    {
        int files = 0;
        long bytes = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            files++;
            bytes += f.Length;
        }
        return (files, bytes);
    }

    private List<StagingRecord> Read()
    {
        try
        {
            if (!File.Exists(_file)) return [];
            var list = JsonSerializer.Deserialize(File.ReadAllText(_file), JobsJson.Default.ListStagingRecord) ?? [];
            return list.Where(r => r is not null && r.Id is { Length: > 0 }).ToList();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log?.Invoke("staging.json could not be read: " + e.Message);
            return [];
        }
    }

    private void Write(List<StagingRecord> all)
    {
        try { AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(all, JobsJson.Default.ListStagingRecord)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke("staging.json could not be written: " + e.Message);
        }
    }
}
