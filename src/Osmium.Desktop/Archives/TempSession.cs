using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Osmium.Core.Archives;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Archives;

/// <summary>A file a cleanup did not delete: where it is now and where it came from.</summary>
/// <param name="Path">Its full path now (in the kept folder, or where it was when it could not be moved).</param>
/// <param name="Name">Its file name.</param>
/// <param name="Archive">The archive it came from; empty when unknown (a file a program saved there).</param>
/// <param name="Encrypted">It came from an encrypted archive: this copy is decrypted and not protected.</param>
/// <param name="Moved">It is in the kept folder (false: still open in a program, left in place and tried again later).</param>
public sealed record KeptFile(string Path, string Name, string Archive, bool Encrypted, bool Moved);

/// <summary>What a cleanup did.</summary>
public sealed record CleanupResult(IReadOnlyList<KeptFile> Kept, int Deleted, int LinksRemoved, int SessionsSkipped)
{
    public static CleanupResult None { get; } = new([], 0, 0, 0);

    /// <summary>The files moved to the kept folder that came from encrypted archives.</summary>
    public int KeptDecrypted => Kept.Count(k => k.Moved && k.Encrypted);

    /// <summary>"Osmium kept 3 files you changed after opening them from archives." with, when some came from encrypted
    /// archives, "2 of them came from encrypted archives and are not encrypted." Empty when nothing was kept.</summary>
    public string Message()
    {
        int moved = Kept.Count(k => k.Moved);
        if (moved == 0) return "";
        string text = $"Osmium kept {Amounts.Files(moved)} you changed after opening them from archives.";
        int plain = KeptDecrypted;
        if (plain > 0)
            text += plain == moved
                ? (moved == 1 ? " It came from an encrypted archive and is not encrypted." : " They came from encrypted archives and are not encrypted.")
                : $" {plain.ToString("N0", CultureInfo.InvariantCulture)} of them came from encrypted archives and {(plain == 1 ? "is" : "are")} not encrypted.";
        return text;
    }
}

/// <summary>A recorded file whose size or last-write time differs from when it was handed out.</summary>
public sealed record ChangedFile(string Path, string Name, string Archive, bool Encrypted);

/// <summary>
/// The private temporary folder for files opened, dragged or copied out of archives. One session folder per process
/// (<c>&lt;random 12 hex&gt;</c>) under <c>%LOCALAPPDATA%\Osmium\tmp</c>, one empty subfolder per operation
/// (<c>op-&lt;n&gt;</c>). The process holds <c>session.lock</c> open without sharing while it runs, which tells a live
/// session from a stale one. Every file handed out is recorded (size, last-write time, archive) in
/// <c>session.json</c>, written atomically after each operation.
/// <para>Cleaning a session (<see cref="Dispose"/>, <see cref="CleanupStale"/>): recorded files that are unchanged are
/// deleted; changed files are never deleted but moved to <c>%LOCALAPPDATA%\Osmium\kept\&lt;yyyy-MM-dd HHmm&gt;
/// &lt;archive stem&gt;</c> (named " - not encrypted" with a note inside when they came from an encrypted archive);
/// files that were not recorded are kept the same way; a file that cannot be moved stays and is recorded as kept. A
/// missing or unreadable session.json keeps every file. Links inside the root (junctions, symbolic links) are removed as
/// links and never followed. Nothing outside the root is touched, and nothing under the kept folder is ever deleted.
/// Every containment check compares whole final paths (<see cref="PathContainment"/>).</para>
/// <para>In the app, the window process only records and unlocks (<see cref="Release"/>); the tray process cleans,
/// through <see cref="CleanupStale"/>, when Osmium exits and at its next start, skipping sessions another live process
/// holds.</para>
/// </summary>
public sealed class TempSession : IDisposable
{
    public const string LockName = "session.lock", RecordName = "session.json", KeptNoteName = "Not encrypted - read me.txt";

    /// <summary>The largest session.json read; a bigger one counts as unreadable (every file kept).</summary>
    private const long MaxRecordBytes = 16 << 20;

    private static readonly object Live = new();
    private static readonly HashSet<string> LiveFolders = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionFile> _files = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private FileStream? _lock;
    private int _next;
    private bool _released;

    /// <summary>The default root of every session: <c>&lt;Local&gt;\tmp</c>.</summary>
    public static string DefaultRoot => Path.Combine(AppPaths.Local, "tmp");

    /// <summary>The default kept folder: <c>&lt;Local&gt;\kept</c>.</summary>
    public static string DefaultKept => Path.Combine(AppPaths.Local, "kept");

    private TempSession(string root, string keptRoot, string folder, FileStream lockStream)
    {
        Root = root;
        KeptRoot = keptRoot;
        Folder = folder;
        _lock = lockStream;
    }

    /// <summary>The root all sessions share.</summary>
    public string Root { get; }
    /// <summary>Where changed files go.</summary>
    public string KeptRoot { get; }
    /// <summary>This session's folder.</summary>
    public string Folder { get; }

    /// <summary>Starts a session: a new folder under <paramref name="root"/> with its lock held.</summary>
    public static TempSession Start(string? root = null, string? keptRoot = null)
    {
        root = Path.GetFullPath(root ?? DefaultRoot);
        keptRoot = Path.GetFullPath(keptRoot ?? DefaultKept);
        if (PathContainment.IsInside(root, keptRoot) || PathContainment.IsInside(keptRoot, root))
            throw new ArgumentException("The kept folder and the temporary root must not contain each other.");
        Directory.CreateDirectory(root);
        RefuseLink(root);
        for (int attempt = 0; ; attempt++)
        {
            string folder = Path.Combine(root, Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant());
            if (Directory.Exists(folder) || File.Exists(folder))
            {
                if (attempt > 16) throw new IOException("Cannot make a temporary session folder.");
                continue;
            }
            Directory.CreateDirectory(folder);
            if (!PathContainment.IsBelow(root, folder)) throw new IOException("The temporary session folder is not inside its root.");
            var stream = new FileStream(Path.Combine(folder, LockName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            lock (Live) LiveFolders.Add(folder);
            return new TempSession(root, keptRoot, folder, stream);
        }
    }

    private static void RefuseLink(string folder)
    {
        if (new DirectoryInfo(folder).LinkTarget is not null) throw new IOException("The temporary root is a link; Osmium does not use it.");
    }

    /// <summary>A new, empty operation folder (<c>op-&lt;n&gt;</c>).</summary>
    public string NewOperationFolder()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            while (true)
            {
                string op = Path.Combine(Folder, "op-" + (++_next).ToString(CultureInfo.InvariantCulture));
                if (Directory.Exists(op) || File.Exists(op)) continue;
                Directory.CreateDirectory(op);
                if (!PathContainment.IsBelow(Folder, op)) throw new IOException("The operation folder is not inside the session.");
                return op;
            }
        }
    }

    /// <summary>
    /// Records files handed out from <paramref name="operationFolder"/> (they must be regular files inside it; any other
    /// path is refused with <see cref="IOException"/> and nothing is recorded) and writes session.json.
    /// </summary>
    public void Record(string operationFolder, IEnumerable<string> files, string archive, bool encrypted)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            if (!PathContainment.IsBelow(Folder, operationFolder)) throw new IOException("The operation folder is not inside the session.");
            var add = new List<SessionFile>();
            foreach (var f in files)
            {
                if (!IsRegularFileInside(operationFolder, f)) throw new IOException("A file to hand out is not a regular file inside its operation folder.");
                var info = new FileInfo(f);
                add.Add(new SessionFile(Path.GetRelativePath(Folder, Path.GetFullPath(f)), info.Length, info.LastWriteTimeUtc, Path.GetFileName(archive), encrypted));
            }
            foreach (var a in add) _files[a.Path] = a;
            Save();
        }
    }

    /// <summary>Whether <paramref name="path"/> exists as a regular file (not a link or junction) whose whole final path
    /// lies below <paramref name="folder"/>.</summary>
    public static bool IsRegularFileInside(string folder, string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            return PathContainment.IsBelow(folder, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>The recorded files whose size or last-write time differ now (a deleted file is not listed).</summary>
    public IReadOnlyList<ChangedFile> Changed()
    {
        lock (_gate)
        {
            var changed = new List<ChangedFile>();
            foreach (var f in _files.Values)
            {
                string full = Path.Combine(Folder, f.Path);
                var info = new FileInfo(full);
                try
                {
                    if (!info.Exists || info.LinkTarget is not null) continue;
                    if (info.Length != f.Size || info.LastWriteTimeUtc != f.LastWriteUtc)
                        changed.Add(new ChangedFile(full, info.Name, f.Archive, f.Encrypted));
                }
                catch (IOException) { }
            }
            return changed;
        }
    }

    /// <summary>
    /// Removes an operation folder whose operation failed or was cancelled: only files it holds that were never recorded
    /// (this run's partial output), links as links. Recorded files stay.
    /// </summary>
    public void RemoveOperation(string operationFolder)
    {
        lock (_gate)
        {
            if (!PathContainment.IsBelow(Folder, operationFolder) || !Directory.Exists(operationFolder)) return;
            var tally = new Tally();
            Walk(Folder, operationFolder, KeptRoot, f => _files.ContainsKey(Path.GetRelativePath(Folder, f)) ? Disposition.Keep : Disposition.Delete,
                tally, moveKept: false, lookup: null, stayed: null);
            RemoveEmpty(Folder, operationFolder, includeTop: true);
        }
    }

    /// <summary>Writes session.json and releases the lock; deletes nothing (the window process's exit). Idempotent.</summary>
    public void Release()
    {
        lock (_gate)
        {
            if (_released) return;
            try { Save(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            _released = true;
            _lock?.Dispose();
            _lock = null;
            lock (Live) LiveFolders.Remove(Folder);
        }
    }

    /// <summary>Releases the session and cleans its folder by the rules (the tray process at exit; tests).</summary>
    public CleanupResult Close()
    {
        Release();
        return CleanFolder(Root, Folder, KeptRoot, DateTime.Now);
    }

    void IDisposable.Dispose() => Close();

    /// <summary>Same as <see cref="Close"/>.</summary>
    public void Dispose() => Close();

    private void Save()
    {
        var record = new SessionRecord { Files = [.. _files.Values] };
        WriteRecord(Folder, record);
    }

    private static void WriteRecord(string folder, SessionRecord record)
    {
        string path = Path.Combine(folder, RecordName), tmp = path + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(record, ArchivesJson.Default.SessionRecord));
        File.Move(tmp, path, overwrite: true);
    }

    private static SessionRecord? ReadRecord(string folder)
    {
        string path = Path.Combine(folder, RecordName);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length > MaxRecordBytes) return null;
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), ArchivesJson.Default.SessionRecord);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return null; }
    }

    // ------------------------------------------------------------------ cleaning

    /// <summary>
    /// Cleans every session folder under <paramref name="root"/> except those a live process holds (its session.lock
    /// cannot be opened) and this process's own live sessions. Never throws for a single file or folder: what cannot be
    /// handled now is kept and tried again next time.
    /// </summary>
    public static CleanupResult CleanupStale(string? root = null, string? keptRoot = null)
    {
        root = Path.GetFullPath(root ?? DefaultRoot);
        keptRoot = Path.GetFullPath(keptRoot ?? DefaultKept);
        if (!Directory.Exists(root)) return CleanupResult.None;
        if (new DirectoryInfo(root).LinkTarget is not null) return CleanupResult.None; // never follow a link at the root
        var kept = new List<KeptFile>();
        int deleted = 0, links = 0, skipped = 0;
        IEnumerable<FileSystemInfo> children;
        try { children = new DirectoryInfo(root).EnumerateFileSystemInfos().ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return CleanupResult.None; }
        foreach (var child in children)
        {
            if (IsLinkOrJunction(child))
            {
                if (RemoveLink(root, child)) links++;
                continue;
            }
            if (child is not DirectoryInfo dir) continue;
            lock (Live) if (LiveFolders.Contains(dir.FullName)) { skipped++; continue; }
            FileStream? held = null;
            try
            {
                string lockPath = Path.Combine(dir.FullName, LockName);
                if (File.Exists(lockPath))
                {
                    try { held = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                    catch (IOException) { skipped++; continue; } // a live process holds it
                    catch (UnauthorizedAccessException) { skipped++; continue; }
                }
                var r = CleanFolder(root, dir.FullName, keptRoot, DateTime.Now, held);
                kept.AddRange(r.Kept);
                deleted += r.Deleted;
                links += r.LinksRemoved;
            }
            finally { held?.Dispose(); }
            TryRemoveSessionShell(root, dir.FullName);
        }
        return new CleanupResult(kept, deleted, links, skipped);
    }

    /// <summary>The session's lock and record go once nothing else is left in it, then the folder itself.</summary>
    private static void TryRemoveSessionShell(string root, string folder)
    {
        try
        {
            if (!Directory.Exists(folder) || !PathContainment.IsBelow(root, folder)) return;
            var rest = Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).ToList();
            if (rest.All(n => n is LockName or RecordName))
            {
                foreach (var n in rest) File.Delete(Path.Combine(folder, n!));
                Directory.Delete(folder);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private enum Disposition { Delete, Keep }

    private sealed class Tally
    {
        public int Deleted, Links;
        public readonly List<KeptFile> Kept = [];
    }

    /// <summary>Applies the rules to one session folder; <paramref name="held"/> is its lock when the caller holds it.</summary>
    private static CleanupResult CleanFolder(string root, string folder, string keptRoot, DateTime now, FileStream? held = null)
    {
        if (!PathContainment.IsBelow(root, folder) || !Directory.Exists(folder)) return CleanupResult.None;
        var record = ReadRecord(folder);
        var byPath = new Dictionary<string, SessionFile>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var f in record?.Files ?? []) byPath[f.Path] = f;
        var tally = new Tally();
        var stillKept = new List<SessionFile>();
        Walk(folder, folder, keptRoot, full =>
        {
            string rel = Path.GetRelativePath(folder, full);
            if (record is null || !byPath.TryGetValue(rel, out var f) || f.Kept) return Disposition.Keep;
            try
            {
                var info = new FileInfo(full);
                return info.Length == f.Size && info.LastWriteTimeUtc == f.LastWriteUtc ? Disposition.Delete : Disposition.Keep;
            }
            catch (IOException) { return Disposition.Keep; }
        }, tally, moveKept: true, lookup: full => byPath.GetValueOrDefault(Path.GetRelativePath(folder, full)), stayed: (full, f) =>
        {
            var info = new FileInfo(full);
            stillKept.Add((f ?? new SessionFile(Path.GetRelativePath(folder, full), info.Exists ? info.Length : 0,
                info.Exists ? info.LastWriteTimeUtc : default, "", false)) with { Kept = true });
        }, now: now);
        RemoveEmpty(folder, folder, includeTop: false);
        bool survivors = Directory.EnumerateFileSystemEntries(folder).Any(e => Path.GetFileName(e) is not (LockName or RecordName));
        try
        {
            if (survivors) WriteRecord(folder, new SessionRecord { Files = stillKept });
            else if (held is null)
            {
                foreach (var n in new[] { RecordName, LockName })
                    if (File.Exists(Path.Combine(folder, n))) File.Delete(Path.Combine(folder, n));
                Directory.Delete(folder);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new CleanupResult(tally.Kept, tally.Deleted, tally.Links, 0);
    }

    private static bool IsLinkOrJunction(FileSystemInfo info) =>
        info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);

    /// <summary>Removes a link itself (never its target), after checking that the link lies inside the root by its
    /// parent's final path (the link's own final path is its target's).</summary>
    private static bool RemoveLink(string root, FileSystemInfo link)
    {
        try
        {
            string? parent = Path.GetDirectoryName(link.FullName);
            if (parent is null || !PathContainment.IsInside(root, parent)) return false;
            if (link is DirectoryInfo d) d.Delete(recursive: false); // a directory link or junction: removes the link only
            else link.Delete();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Walks <paramref name="top"/> (inside the session <paramref name="folder"/>) without following links: links are
    /// removed, files are deleted or kept as <paramref name="decide"/> says. Kept files are moved to the kept folder when
    /// <paramref name="moveKept"/>; <paramref name="lookup"/> gives a file's record and <paramref name="stayed"/> learns
    /// each kept file that could not be moved.
    /// </summary>
    private static void Walk(string folder, string top, string keptRoot, Func<string, Disposition> decide, Tally tally, bool moveKept,
        Func<string, SessionFile?>? lookup, Action<string, SessionFile?>? stayed, DateTime now = default)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(top));
        while (pending.TryPop(out var dir))
        {
            List<FileSystemInfo> entries;
            try { entries = dir.EnumerateFileSystemInfos().ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var e in entries)
            {
                if (IsLinkOrJunction(e))
                {
                    if (RemoveLink(folder, e)) tally.Links++;
                    continue;
                }
                if (e is DirectoryInfo d) { pending.Push(d); continue; }
                if (dir.FullName == Path.GetFullPath(folder) && e.Name is LockName or RecordName or RecordName + ".tmp") continue;
                if (!PathContainment.IsBelow(folder, e.FullName)) continue;
                if (decide(e.FullName) == Disposition.Delete)
                {
                    try { e.Delete(); tally.Deleted++; continue; }
                    catch (Exception x) when (x is IOException or UnauthorizedAccessException) { /* locked: kept, tried again next time */ }
                }
                if (!moveKept) continue;
                var known = lookup?.Invoke(e.FullName);
                string? moved = MoveToKept(folder, e.FullName, keptRoot, known, now);
                if (moved is not null)
                    tally.Kept.Add(new KeptFile(moved, Path.GetFileName(moved), known?.Archive ?? "", known?.Encrypted ?? false, true));
                else
                {
                    stayed?.Invoke(e.FullName, known);
                    tally.Kept.Add(new KeptFile(e.FullName, e.Name, known?.Archive ?? "", known?.Encrypted ?? false, false));
                }
            }
        }
    }

    /// <summary>
    /// Moves a kept file to <c>&lt;kept&gt;\&lt;yyyy-MM-dd HHmm&gt; &lt;archive stem&gt;[ - not encrypted]\&lt;path inside its
    /// operation folder&gt;</c> under a free name; returns the new path, or null when it cannot be moved now.
    /// </summary>
    private static string? MoveToKept(string folder, string full, string keptRoot, SessionFile? known, DateTime now)
    {
        try
        {
            string rel = Path.GetRelativePath(folder, full);
            // Drop the operation folder ("op-3\docs\a.txt" → "docs\a.txt").
            int sep = rel.IndexOf(Path.DirectorySeparatorChar);
            if (sep > 0 && rel.StartsWith("op-", StringComparison.Ordinal)) rel = rel[(sep + 1)..];
            string stem = known is { Archive.Length: > 0 } ? ArchiveSources.StemOf(known.Archive) : "files";
            bool plain = known?.Encrypted == true;
            string group = now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture) + " " + stem + (plain ? " - not encrypted" : "");
            string groupPath = Path.Combine(keptRoot, group);
            string target = Path.Combine(groupPath, rel);
            if (!PathContainment.IsBelow(keptRoot, target)) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!PathContainment.IsBelow(keptRoot, Path.GetDirectoryName(target)!)) return null;
            target = FreeName(target);
            File.Move(full, target);
            if (plain) WriteKeptNote(groupPath, known!.Archive);
            return target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static string FreeName(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int n = 2; ; n++)
        {
            string p = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(p) && !Directory.Exists(p)) return p;
        }
    }

    /// <summary>The note in a kept folder of copies from an encrypted archive: they are decrypted and not protected.</summary>
    internal static string KeptNoteText(string archive) =>
        $"The files in this folder were opened from the encrypted archive {archive} and changed afterwards.{Environment.NewLine}"
        + $"They are decrypted copies: they are not encrypted, and anyone who can read this folder can read them.{Environment.NewLine}"
        + $"Put them back into an encrypted archive, or delete them, when you no longer need them here.{Environment.NewLine}";

    private static void WriteKeptNote(string groupPath, string archive)
    {
        string note = Path.Combine(groupPath, KeptNoteName);
        if (!File.Exists(note)) File.WriteAllText(note, KeptNoteText(archive));
    }

    /// <summary>Removes empty folders below <paramref name="top"/> (and <paramref name="top"/> itself when asked), deepest
    /// first; never follows links (they were removed before).</summary>
    private static void RemoveEmpty(string folder, string top, bool includeTop)
    {
        var all = new List<DirectoryInfo>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(top));
        while (pending.TryPop(out var d))
        {
            all.Add(d);
            try
            {
                foreach (var c in d.EnumerateDirectories())
                    if (!IsLinkOrJunction(c)) pending.Push(c);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        for (int i = all.Count - 1; i >= 0; i--)
        {
            var d = all[i];
            if (i == 0 && !includeTop) break;
            try
            {
                if (PathContainment.IsBelow(folder, d.FullName) && !d.EnumerateFileSystemInfos().Any()) d.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>What the Archives page says about copies that were changed after they were opened from archives.</summary>
public static class ChangedCopies
{
    /// <summary>
    /// "2 files you opened were changed. Archives are read-only here." and, when any came from an encrypted archive,
    /// that those copies are not encrypted. Empty for none.
    /// </summary>
    public static string Message(IReadOnlyList<ChangedFile> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        if (changed.Count == 0) return "";
        string text = changed.Count == 1
            ? "1 file you opened was changed. Archives are read-only here."
            : $"{changed.Count.ToString("N0", CultureInfo.InvariantCulture)} files you opened were changed. Archives are read-only here.";
        int plain = changed.Count(c => c.Encrypted);
        if (plain > 0)
            text += changed.Count == 1 ? " This copy came from an encrypted archive and is not encrypted."
                : plain == changed.Count ? " These copies came from encrypted archives and are not encrypted."
                : $" {plain.ToString("N0", CultureInfo.InvariantCulture)} of them came from encrypted archives and {(plain == 1 ? "is" : "are")} not encrypted.";
        return text;
    }

    /// <summary>Copies each changed file into <paramref name="folder"/> under a free name (never replacing a file);
    /// returns the paths written. A file that cannot be copied is left out and named in <paramref name="failed"/>.</summary>
    public static IReadOnlyList<string> SaveAll(IEnumerable<ChangedFile> changed, string folder, out IReadOnlyList<string> failed)
    {
        var written = new List<string>();
        var bad = new List<string>();
        Directory.CreateDirectory(folder);
        foreach (var c in changed)
        {
            try
            {
                string name = Path.GetFileName(c.Path);
                string target = Path.Combine(folder, name);
                for (int n = 2; File.Exists(target) || Directory.Exists(target); n++)
                    target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
                File.Copy(c.Path, target, overwrite: false);
                written.Add(target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { bad.Add(c.Name); }
        }
        failed = bad;
        return written;
    }
}
