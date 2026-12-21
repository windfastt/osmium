using Osmium.Core.Planning;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Watch;

/// <summary>What a watch folder is doing, for the Watched folders list and the tray.</summary>
public enum WatchFolderStateKind { Off, Watching, Paused, NotFound, Error }

/// <summary>A watch folder's state and the words shown for it.</summary>
public sealed record WatchFolderStatus(WatchFolderStateKind Kind, string Text);

/// <summary>
/// Decides when a file in a watched folder is "settled" (no changes for SettleSeconds and openable without another
/// program writing to it) and should be compressed. Pure logic with an injectable clock, file probe and busy test, so
/// it is unit-testable. Osmium's own partial and staging files, and whatever a running job writes, are never taken.
/// </summary>
public sealed class WatchFolderEngine
{
    /// <summary>The state text of a folder that may not run because new archives must be encrypted.</summary>
    public const string PausedForEncryption = "Paused: encryption is on, but this folder has no password";

    /// <summary>The shortest settle time, whatever a hand-edited settings file says.</summary>
    public const int MinSettleSeconds = 2;

    /// <summary>After a failed probe of a file whose size and time had settled, how long until it is tried again.</summary>
    public static readonly TimeSpan ProbeRetry = TimeSpan.FromSeconds(2);

    /// <summary>Ticks this far apart mean the PC slept (or Osmium was stopped meanwhile): files touched before the gap
    /// wait a whole settle time again, even when the wake was not reported.</summary>
    public static readonly TimeSpan SleepGap = TimeSpan.FromSeconds(60);

    /// <summary>At most this many compressed versions are remembered (the oldest are forgotten first).</summary>
    public const int DoneCapacity = 50_000;

    /// <summary>The folder archives go to when a watch folder's output folder is not one plain relative name.</summary>
    public const string DefaultOutputSubfolder = "_osmium";

    /// <summary>The longest a file whose job could not be made waits before it is tried again.</summary>
    public static readonly TimeSpan LongestJobRetry = TimeSpan.FromHours(1);

    /// <param name="Failures">How many times in a row no job could be made for this version.</param>
    private sealed record PendingFile(WatchFolderConfig Config, string Path, DateTime LastChange, long Size, DateTime Mtime, bool Settled = false,
        int Failures = 0);

    private readonly Func<DateTime> _now;
    private readonly Func<string, bool> _probe;
    private readonly Dictionary<string, PendingFile> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingFile> _taking = new(StringComparer.OrdinalIgnoreCase);
    // Each remembered version carries the stamp it was queued with: an entry of the order queue whose stamp is no longer
    // current (forgotten by Untake or Release, then remembered again) evicts nothing.
    private readonly Dictionary<string, (long Size, DateTime Mtime, long Stamp)> _done = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(string Path, long Stamp)> _doneOrder = new();
    private long _doneStamp;
    private readonly HashSet<string> _announced = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private DateTime? _lastTick;

    /// <param name="clock">UTC now (a fake in tests).</param>
    /// <param name="canOpenExclusively">Whether no other program writes to the file now.</param>
    public WatchFolderEngine(Func<DateTime>? clock = null, Func<string, bool>? canOpenExclusively = null)
    {
        _now = clock ?? (() => DateTime.UtcNow);
        _probe = canOpenExclusively ?? DefaultProbe;
        _ = OwnFolders(); // worked out here, not first under the lock
    }

    /// <summary>The settings in effect: the configured folders (an event goes to the most specific one) and whether new
    /// archives must be encrypted. Null: only the folder each call names, never paused.</summary>
    public Func<OsmiumSettings>? Settings { get; init; }

    /// <summary>True for paths a running job writes (and for a while after it ended): never taken.</summary>
    public Func<string, bool>? IsBusy { get; init; }

    /// <summary>Whether a watch folder can be reached now (a network folder may be away for a while); by default whether
    /// it exists.</summary>
    public Func<string, bool>? FolderReachable { get; init; }

    /// <summary>Whether <paramref name="c"/>'s folder can be reached now: a file that cannot be found there is not
    /// known to be gone.</summary>
    public bool CanReach(WatchFolderConfig c)
    {
        try { return FolderReachable?.Invoke(c.Path) ?? Directory.Exists(c.Path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>A file that waited was dropped because it is gone from a folder that can be reached (raised on the
    /// thread that ticks).</summary>
    public event Action<string>? Vanished;

    /// <summary>Raised once per folder per session when it first pauses because encryption is on (the tray logs it and
    /// shows one balloon); with the folder and the state text.</summary>
    public event Action<string, string>? Paused;

    public int PendingCount { get { lock (_lock) return _pending.Count; } }

    /// <summary>How many compressed versions are remembered.</summary>
    public int DoneCount { get { lock (_lock) return _done.Count; } }

    /// <summary>Tests: how many versions are remembered before the oldest are forgotten.</summary>
    internal int DoneLimit { get; init; } = DoneCapacity;

    /// <summary>Tests: the length of the queue that orders remembered versions by age.</summary>
    internal int DoneOrderCount { get { lock (_lock) return _doneOrder.Count; } }

    /// <summary>The state of <paramref name="folder"/>: off, watching, paused (encryption is on and the folder has no
    /// password of its own), not found, or the watcher's last error.</summary>
    public WatchFolderStatus StateOf(WatchFolderConfig folder)
    {
        var s = Settings?.Invoke();
        if (s is not null && (!s.Watch.Enabled || !folder.Enabled)) return new(WatchFolderStateKind.Off, "Off");
        if (!folder.Enabled) return new(WatchFolderStateKind.Off, "Off");
        if (s is not null && PausedFor(s))
        {
            Announce(folder.Path);
            return new(WatchFolderStateKind.Paused, PausedForEncryption);
        }
        if (NotWatchable(folder.Path) is { } why) return new(WatchFolderStateKind.Error, "Not watching: " + why);
        if (!Directory.Exists(folder.Path)) return new(WatchFolderStateKind.NotFound, "Folder not found");
        lock (_lock)
            if (_errors.TryGetValue(Key(folder.Path), out var error)) return new(WatchFolderStateKind.Error, "Not watching: " + error);
        return new(WatchFolderStateKind.Watching, "Watching");
    }

    /// <summary>Watch folders cannot ask for a password, and none has one of its own: while new archives must be
    /// encrypted, every watch folder pauses rather than write a plain archive.</summary>
    private static bool PausedFor(OsmiumSettings s) => s.Security.EncryptByDefault;

    private void Announce(string folder)
    {
        bool first;
        lock (_lock) first = _announced.Add(Key(folder));
        if (first) Paused?.Invoke(folder, PausedForEncryption);
    }

    /// <summary>The watcher of <paramref name="folder"/> failed (null: it works again).</summary>
    public void ReportError(string folder, string? message)
    {
        lock (_lock)
        {
            if (message is null) _errors.Remove(Key(folder));
            else _errors[Key(folder)] = message;
        }
    }

    private static string Key(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    /// <summary>A folder's identity: its full path without a trailing separator (compared ignoring case).</summary>
    public static string FolderKey(string folder) => Key(folder);

    /// <summary>A watch folder's output folder: one plain relative folder name, otherwise <see cref="DefaultOutputSubfolder"/>
    /// (no root, separator, "..", ':', or reserved device name).</summary>
    public static string OutputSubfolderOf(WatchFolderConfig c)
    {
        string name = c.OutputSubfolder?.Trim() ?? "";
        bool plain = name.Length > 0 && name.Length <= 120 && name is not ("." or "..")
            && name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) < 0 && !name.Any(char.IsControl)
            && !name.EndsWith('.') && !IsDeviceName(name);
        return plain ? name : DefaultOutputSubfolder;
    }

    /// <summary>The folder a watch folder's archives go to: <see cref="OutputSubfolderOf"/> inside the watch folder,
    /// whatever the settings file says.</summary>
    public static string OutputFolderOf(WatchFolderConfig c) => Path.Combine(c.Path, OutputSubfolderOf(c));

    private static bool IsDeviceName(string name)
    {
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³'));
    }

    /// <summary>The settle time of <paramref name="c"/>, at least <see cref="MinSettleSeconds"/>.</summary>
    public static int SettleSecondsOf(WatchFolderConfig c) => Math.Max(MinSettleSeconds, c.SettleSeconds);

    /// <summary>Osmium's own transient names, ignored whatever the folder's Exclude says: part files of archives and
    /// extracted files being written, and the Extract here staging folders with everything below them.</summary>
    public static bool IsTransient(string relativePath)
    {
        var parts = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p.StartsWith(".osmium-extract-", StringComparison.OrdinalIgnoreCase) || p.StartsWith(".osmium-probe-", StringComparison.OrdinalIgnoreCase)) return true;
            if (i == parts.Length - 1 && (p.Contains(".osmium-part-", StringComparison.OrdinalIgnoreCase) || p.Contains(".partial-", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private sealed record OwnData(string? Override, string[] Folders);

    private static volatile OwnData? s_own;

    /// <summary>Osmium's own data folders (settings, history, logs, its temporary and kept files), as full paths: made
    /// once from the paths alone, without touching the disk, and again only when the data folder is replaced.</summary>
    private static string[] OwnFolders()
    {
        string? over = AppPaths.Override;
        if (s_own is { } own && own.Override == over) return own.Folders;
        var folders = new List<string>();
        foreach (var f in new[] { AppPaths.Roaming, AppPaths.Local, Archives.TempSession.DefaultRoot, Archives.TempSession.DefaultKept })
        {
            // Without a profile folder the path is relative and names nothing of Osmium's.
            if (!Path.IsPathFullyQualified(f)) continue;
            try { folders.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        s_own = new OwnData(over, [.. folders]);
        return s_own.Folders;
    }

    /// <summary>Whether <paramref name="path"/> is one of Osmium's own data files: a job writes its history and log,
    /// so a watch folder that took them would start a job for every job it ran.</summary>
    public static bool IsOwnData(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        foreach (var f in OwnFolders())
            if (full.Equals(f, StringComparison.OrdinalIgnoreCase) || IsBelow(full, f)) return true;
        return false;
    }

    private static bool IsSystemName(string part) =>
        part.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) || part.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase);

    private static bool IsOldRecycleBinName(string part) =>
        part.Equals("RECYCLER", StringComparison.OrdinalIgnoreCase) || part.Equals("RECYCLED", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="path"/> lies in a Recycle Bin or in Windows' System Volume Information below the
    /// watch folder <paramref name="folder"/>: a file deleted from a watched drive moves into its Recycle Bin, and taking
    /// it from there would never end. Only the part of the path below the watch folder counts. "$Recycle.Bin" and
    /// "System Volume Information" count in any of its folders; the older Recycle Bins, "RECYCLER" and "RECYCLED", only
    /// directly below a watch folder that is the root of a drive or share, since elsewhere those are ordinary names a
    /// user may give a folder.</summary>
    public static bool IsInSystemFolder(string folder, string path)
    {
        string top, full;
        try { top = Path.GetFullPath(folder); full = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        if (!IsBelow(full, top)) return false;
        string rel = Path.GetRelativePath(top, full);
        bool driveRoot = string.Equals(Path.TrimEndingDirectorySeparator(Path.GetPathRoot(top) ?? ""), Path.TrimEndingDirectorySeparator(top),
            StringComparison.OrdinalIgnoreCase);
        var parts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length - 1; i++) // folders only: the last part is the file itself
            if (IsSystemName(parts[i]) || i == 0 && driveRoot && IsOldRecycleBinName(parts[i])) return true;
        return false;
    }

    /// <summary>Why <paramref name="folder"/> cannot be a watch folder, or null when it can: it is, or lies inside, one
    /// of Osmium's own data folders, a Recycle Bin or System Volume Information, whose files a watch folder never takes.
    /// Only the folder's own path counts, and RECYCLER and RECYCLED not at all (a user's folder may have those names).
    /// <paramref name="listed"/>: the folder is already in the list (it must be removed), not one being added.</summary>
    private static string? Unwatchable(string folder, bool listed)
    {
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        string? what = null;
        foreach (var f in OwnFolders())
        {
            if (full.Equals(f, StringComparison.OrdinalIgnoreCase)) what = "is one of Osmium's own data folders, which hold its settings, history, logs or temporary files";
            else if (IsBelow(full, f)) what = "is inside one of Osmium's own data folders, which hold its settings, history, logs or temporary files";
            if (what is not null) break;
        }
        if (what is null)
        {
            string root = Path.GetPathRoot(full) ?? "";
            var parts = full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length && what is null; i++)
            {
                if (!IsSystemName(parts[i])) continue;
                bool bin = parts[i].Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase);
                bool itself = i == parts.Length - 1;
                what = (itself, bin) switch
                {
                    (true, true) => "is a Recycle Bin",
                    (false, true) => "is inside a Recycle Bin",
                    (true, false) => "is Windows' System Volume Information folder",
                    (false, false) => "is inside Windows' System Volume Information folder",
                };
            }
        }
        if (what is null) return null;
        return $"{folder} {what}. A watch folder never takes files from there. " + (listed ? "Remove it from the list of watch folders." : "Choose another folder.");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string? Override, string Folder), string?> s_unwatchable = new();

    /// <summary>Why the configured watch folder <paramref name="folder"/> is not watched and none of its files is taken
    /// (it is one of Osmium's own data folders, a Recycle Bin or System Volume Information, or inside one), or null when
    /// it may be. A settings file saved by an earlier version, or edited by hand, may list such a folder. Worked out once
    /// per folder.</summary>
    public static string? NotWatchable(string folder)
    {
        // Keyed by the path as configured: a lookup per file, the path's work only once.
        var id = (AppPaths.Override, folder);
        if (s_unwatchable.TryGetValue(id, out var why)) return why;
        why = Unwatchable(folder, listed: true);
        if (s_unwatchable.Count >= 256) s_unwatchable.Clear();
        s_unwatchable[id] = why;
        return why;
    }

    public bool Accepts(WatchFolderConfig c, string path)
    {
        if (NotWatchable(c.Path) is not null || IsOwnData(path) || IsInSystemFolder(c.Path, path)) return false;
        var name = Path.GetFileName(path);
        string rel = Path.GetRelativePath(c.Path, path).Replace('\\', '/');
        if (rel == "." || rel == ".." || rel.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(rel)) return false;
        if (!c.IncludeSubfolders && rel.Contains('/')) return false;
        string output = OutputSubfolderOf(c);
        if (rel.StartsWith(output + "/", StringComparison.OrdinalIgnoreCase)) return false;
        if (IsTransient(rel)) return false;
        return Patterns(c.Include).Any(p => p.IsMatch(name)) && !Patterns(c.Exclude).Any(p => p.IsMatch(name));
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.RegularExpressions.Regex[]> s_patterns = new(StringComparer.Ordinal);

    /// <summary>A folder's ';'-separated patterns, made once (a busy folder sends thousands of events).</summary>
    private static System.Text.RegularExpressions.Regex[] Patterns(string? patterns)
    {
        string key = patterns ?? "";
        if (s_patterns.TryGetValue(key, out var made)) return made;
        made = key.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Glob.ToRegex).ToArray();
        if (s_patterns.Count < 256) s_patterns[key] = made;
        return made;
    }

    /// <summary>The configured folder an event about <paramref name="path"/> belongs to: the most specific one that
    /// contains it (whole-path comparison). Null when it lies in none.</summary>
    public static WatchFolderConfig? MostSpecific(IEnumerable<WatchFolderConfig> folders, string path)
    {
        WatchFolderConfig? best = null;
        int bestLength = -1;
        string full = Path.GetFullPath(path);
        foreach (var f in folders)
        {
            if (string.IsNullOrWhiteSpace(f.Path)) continue;
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(f.Path));
            bool inside = IsBelow(full, root);
            if (inside && root.Length > bestLength) { best = f; bestLength = root.Length; }
        }
        return best;
    }

    /// <summary>Whether <paramref name="inner"/> lies below <paramref name="outer"/> (full paths; <paramref name="outer"/>
    /// may end in a separator, as a drive's root does).</summary>
    public static bool IsBelow(string inner, string outer) => Archives.PathContainment.IsBelowByName(outer, inner);

    /// <summary>Whether <paramref name="folder"/> may be added to <paramref name="folders"/>: refused when it is listed
    /// already or is, or lies inside, one of Osmium's own data folders, a Recycle Bin or System Volume Information; a warning when it lies inside a watched folder that includes its subfolders, or a watched folder lies
    /// inside it (its files then go by the inner folder's settings).</summary>
    public static (string? Refusal, string? Warning) CheckNew(IEnumerable<WatchFolderConfig> folders, string folder)
    {
        if (Unwatchable(folder, listed: false) is { } refused) return (refused, null);
        string key = Key(folder);
        var listed = folders.Where(f => !string.IsNullOrWhiteSpace(f.Path)).ToList();
        foreach (var f in listed)
            if (string.Equals(Key(f.Path), key, StringComparison.OrdinalIgnoreCase))
                return ($"{f.Path} is already a watched folder.", null);
        foreach (var f in listed)
        {
            string other = Key(f.Path);
            if (f.IncludeSubfolders && IsBelow(key, other))
                return (null, $"{folder} is inside {f.Path}, which is also watched. Its files will be compressed with the settings of {folder}, not those of {f.Path}.");
            if (IsBelow(other, key))
                return (null, $"{f.Path}, which is also watched, is inside {folder}. Its files will still be compressed with the settings of {f.Path}.");
        }
        return (null, null);
    }

    private static string KeyOrPath(string folder)
    {
        try { return Key(folder); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return folder; }
    }

    /// <summary>Why <paramref name="folders"/> cannot be saved, or null when they can.</summary>
    public static string? CannotSave(IEnumerable<WatchFolderConfig> folders)
    {
        var listed = folders.Where(f => !string.IsNullOrWhiteSpace(f.Path)).ToList();
        foreach (var f in listed)
            if (Unwatchable(f.Path, listed: true) is { } refusal) return refusal;
        return ListedTwice(listed);
    }

    /// <summary>Why <paramref name="folders"/> cannot be saved: a folder listed twice; null when none is.</summary>
    public static string? ListedTwice(IEnumerable<WatchFolderConfig> folders)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in folders.Where(f => !string.IsNullOrWhiteSpace(f.Path)))
            if (!seen.Add(KeyOrPath(f.Path))) return $"{f.Path} is listed twice as a watched folder. Remove one of them.";
        return null;
    }

    /// <summary>The folder's options in effect for an event about <paramref name="path"/> that the watcher of
    /// <paramref name="c"/> saw: the current settings' entry for that folder (the settings are replaced as a whole, so the
    /// watcher's own copy may be old), or null when the folder may not take it (a nested folder is more specific, the
    /// folder is off or gone, or watching is off or paused).</summary>
    private WatchFolderConfig? Current(WatchFolderConfig c, string path)
    {
        var s = Settings?.Invoke();
        if (s is null) return c.Enabled ? c : null;
        if (!s.Watch.Enabled || PausedFor(s)) return null;
        return Owner(s, c, path);
    }

    private static bool SameFolder(WatchFolderConfig a, WatchFolderConfig b) => string.Equals(Key(a.Path), Key(b.Path), StringComparison.OrdinalIgnoreCase);

    /// <summary>Called for every file-system event (created/changed/renamed).</summary>
    public void Touch(WatchFolderConfig c, string path, long size, DateTime mtime)
    {
        if (Settings?.Invoke() is { } st && st.Watch.Enabled && PausedFor(st)) { Announce(c.Path); return; }
        if (Current(c, path) is not { } current || !Accepts(current, path)) return;
        if (IsBusy?.Invoke(path) == true) return;
        lock (_lock)
        {
            if (_done.TryGetValue(path, out var v) && v.Size == size && v.Mtime == mtime)
            {
                // That version was compressed already: an earlier event of this copy must not bring it back.
                _pending.Remove(path);
                return;
            }
            // Removed and added again, so the key keeps the latest casing of a renamed file. The same version keeps
            // its count of failed jobs.
            int failures = _pending.TryGetValue(path, out var was) && was.Size == size && was.Mtime == mtime ? was.Failures : 0;
            _pending.Remove(path);
            _pending[path] = new PendingFile(current, path, _now(), size, mtime, Failures: failures);
        }
    }

    /// <summary>The files of the folder <paramref name="key"/> (<see cref="FolderKey"/>) that wait to settle, or that
    /// a tick held for a job that is not made yet.</summary>
    public IReadOnlyList<string> PendingIn(string key)
    {
        lock (_lock)
            return _pending.Values.Concat(_taking.Values).Where(p => string.Equals(Key(p.Config.Path), key, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Path).ToList();
    }

    /// <summary>Every file that waits to settle, or that a tick held for a job that is not made yet, whichever folder
    /// it belongs to.</summary>
    public IReadOnlyList<string> AllPending()
    {
        lock (_lock)
            return _pending.Keys.Concat(_taking.Keys).ToList();
    }

    /// <summary>Whether <paramref name="path"/> waits to settle, or a tick holds it for a job.</summary>
    public bool Holds(string path)
    {
        lock (_lock) return _pending.ContainsKey(path) || _taking.ContainsKey(path);
    }

    /// <summary>Tests: the version of <paramref name="path"/> a tick holds, or null.</summary>
    internal (long Size, DateTime Mtime)? HeldVersion(string path)
    {
        lock (_lock) return _taking.TryGetValue(path, out var p) ? (p.Size, p.Mtime) : null;
    }

    /// <summary>A file a tick held became a job: it is no longer held; returns the version taken (null: not held).</summary>
    public (long Size, DateTime Mtime)? Took(string path)
    {
        lock (_lock)
            return _taking.Remove(path, out var p) ? (p.Size, p.Mtime) : null;
    }

    /// <summary>No job could be made for a file a tick held: it waits again, twice as long as the time before
    /// (from its settle time, at most <see cref="LongestJobRetry"/>). Returns how many times in a row that failed.</summary>
    public int Untake(string path)
    {
        lock (_lock)
        {
            if (!_taking.Remove(path, out var p)) return 0;
            _done.Remove(path);
            _pending[path] = p = p with { LastChange = _now(), Settled = false, Failures = p.Failures + 1 };
            return p.Failures;
        }
    }

    /// <summary>A file a tick held may not be taken by the folder it was held for (the settings changed meanwhile): it
    /// waits again, and the next tick hands it to the folder that holds it now, or drops it when none does.</summary>
    public void Release(string path)
    {
        lock (_lock)
        {
            if (!_taking.Remove(path, out var p)) return;
            _done.Remove(path);
            // A newer version that arrived meanwhile decides.
            if (!_pending.ContainsKey(path)) _pending[path] = p with { LastChange = _now(), Settled = false };
        }
    }

    private static TimeSpan WaitOf(PendingFile p) => p.Settled ? ProbeRetry : JobRetryOf(p.Config, p.Failures);

    /// <summary>How long a file of <paramref name="c"/> waits after <paramref name="failures"/> failed jobs in a row (none:
    /// its settle time).</summary>
    public static TimeSpan JobRetryOf(WatchFolderConfig c, int failures)
    {
        double settle = SettleSecondsOf(c);
        return TimeSpan.FromSeconds(Math.Min(settle * Math.Pow(2, Math.Clamp(failures, 0, 30)), Math.Max(settle, LongestJobRetry.TotalSeconds)));
    }

    /// <summary>Every pending file waits a full settle time again (after the PC woke from sleep).</summary>
    public void ResetSettle()
    {
        lock (_lock)
        {
            var now = _now();
            foreach (var (k, p) in _pending.ToList()) _pending[k] = p with { LastChange = now, Settled = false };
        }
    }

    /// <summary>Returns files that are ready to compress (each exactly once per version). <paramref name="stat"/>
    /// returns null for a file that no longer exists or may no longer be taken (hidden, system, offline).</summary>
    /// <param name="hold">The files returned stay listed by <see cref="PendingIn"/> until <see cref="Took"/> or
    /// <see cref="Untake"/> is called for each.</param>
    public List<(WatchFolderConfig Config, string Path)> Tick(Func<string, (long Size, DateTime Mtime)?> stat, bool hold = false)
    {
        var s = Settings?.Invoke();
        var due = new List<PendingFile>();
        lock (_lock)
        {
            var now = _now();
            var gapFrom = _lastTick is { } last && now - last > SleepGap ? last : (DateTime?)null;
            _lastTick = now;
            foreach (var (key, entry) in _pending.ToList())
            {
                var p = entry;
                if (s is not null)
                {
                    // The folder's options as they are now: a file waiting keeps no old ones.
                    // A nested folder added or removed meanwhile: the folder that owns the file now takes it over.
                    var current = !s.Watch.Enabled || PausedFor(s) ? null
                        : MostSpecific(s.Watch.Folders, p.Path) is { Enabled: true } owner ? owner : null;
                    if (current is null || !Accepts(current, p.Path)) { _pending.Remove(key); continue; }
                    if (!ReferenceEquals(current, p.Config)) _pending[key] = p = p with { Config = current };
                }
                // A clock that stepped back counts as a fresh change, so the file still waits a whole settle time; so
                // does a gap in the ticks (a sleep), for the files touched before it.
                if (now < p.LastChange || p.LastChange <= gapFrom) { _pending[key] = p with { LastChange = now, Settled = false }; continue; }
                var wait = WaitOf(p);
                if (now - p.LastChange < wait) continue;
                due.Add(p);
            }
        }

        // The file system is asked outside the lock: watcher events go on meanwhile.
        var checkedFiles = new List<(PendingFile File, (long Size, DateTime Mtime)? Stat, bool Free, bool Busy, bool Away)>();
        foreach (var p in due)
        {
            var st = stat(p.Path);
            bool busy = st is not null && IsBusy?.Invoke(p.Path) == true;
            bool free = st is not null && !busy && st.Value.Size == p.Size && st.Value.Mtime == p.Mtime && st.Value.Size >= p.Config.MinSize && _probe(p.Path);
            // Not found: gone, unless its folder cannot be reached now (a network folder that is away for a while).
            bool away = st is null && !CanReach(p.Config);
            checkedFiles.Add((p, st, free, busy, away));
        }

        var ready = new List<(WatchFolderConfig, string)>();
        var vanished = new List<string>();
        lock (_lock)
        {
            var now = _now();
            foreach (var (p, st, free, busy, away) in checkedFiles)
            {
                // Changed meanwhile by a newer event: that one decides.
                if (!_pending.TryGetValue(p.Path, out var current) || !ReferenceEquals(current, p)) continue;
                if (away) { _pending[p.Path] = p with { LastChange = now, Settled = false }; continue; } // looked at again later
                if (st is null) { _pending.Remove(p.Path); vanished.Add(p.Path); continue; }       // gone, or not eligible
                if (busy) { _pending.Remove(p.Path); continue; }                                    // Osmium's own
                if (_done.TryGetValue(p.Path, out var v) && (v.Size, v.Mtime) == st.Value) { _pending.Remove(p.Path); continue; }
                if (st.Value.Size != p.Size || st.Value.Mtime != p.Mtime)                          // still changing
                {
                    _pending[p.Path] = p with { LastChange = now, Size = st.Value.Size, Mtime = st.Value.Mtime, Settled = false, Failures = 0 };
                    continue;
                }
                if (st.Value.Size < p.Config.MinSize) { _pending.Remove(p.Path); continue; }
                if (!free) { _pending[p.Path] = p with { LastChange = now, Settled = true }; continue; } // another program writes it
                _pending.Remove(p.Path);
                Remember(p.Path, (p.Size, p.Mtime));
                if (hold) _taking[p.Path] = p;
                ready.Add((p.Config, p.Path));
            }
        }
        foreach (var path in vanished) Vanished?.Invoke(path);
        return ready;
    }

    /// <summary>The current entry of <paramref name="c"/>'s folder when it is the most specific configured folder of
    /// <paramref name="path"/> and on; otherwise null.</summary>
    private static WatchFolderConfig? Owner(OsmiumSettings s, WatchFolderConfig c, string path)
    {
        var owner = MostSpecific(s.Watch.Folders, path);
        return owner is not null && owner.Enabled && (ReferenceEquals(owner, c) || SameFolder(owner, c)) ? owner : null;
    }

    private void Remember(string path, (long Size, DateTime Mtime) version)
    {
        if (_done.TryGetValue(path, out var known)) _done[path] = (version.Size, version.Mtime, known.Stamp);
        else
        {
            long stamp = ++_doneStamp;
            _done[path] = (version.Size, version.Mtime, stamp);
            _doneOrder.Enqueue((path, stamp));
        }
        while (_done.Count > DoneLimit && _doneOrder.TryDequeue(out var oldest))
            if (IsCurrent(oldest)) _done.Remove(oldest.Path);
        // Entries left behind by Untake and Release never outnumber the live ones by much: the queue stays bounded by
        // the remembered versions however often a job fails or a file is released.
        if (_doneOrder.Count > 2 * _done.Count + 64)
        {
            var live = _doneOrder.Where(IsCurrent).ToList();
            _doneOrder.Clear();
            foreach (var e in live) _doneOrder.Enqueue(e);
        }
    }

    private bool IsCurrent((string Path, long Stamp) entry) => _done.TryGetValue(entry.Path, out var v) && v.Stamp == entry.Stamp;

    /// <summary>Whether a file may be taken: it opens for reading while others may only read it, so no other program
    /// writes to it (a viewer that only reads does not hold it back).</summary>
    private static bool DefaultProbe(string path)
    {
        try { using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
