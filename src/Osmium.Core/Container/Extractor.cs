using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using Osmium.Core.Crypto;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Container;

public static class PathSafety
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3", "CONIN$", "CONOUT$", "CLOCK$",
    };

    /// <summary>Validates an archive path (FORMAT §7). Returns an error message or null.</summary>
    public static string? Validate(string path)
    {
        if (string.IsNullOrEmpty(path)) return "empty path";
        if (path.Length > 32767) return "path too long";
        if (path.StartsWith('/')) return "absolute path";
        foreach (char c in path)
        {
            if (c < 32 || c == '\\' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                return $"invalid character U+{(int)c:X4}";
        }
        foreach (var part in path.Split('/'))
        {
            if (part.Length == 0) return "empty path component";
            if (part is "." or "..") return "relative component '" + part + "'";
            if (part.EndsWith('.') || part.EndsWith(' ')) return "component ends with dot or space";
            if (IsDeviceName(part)) return "reserved device name '" + (part.Contains('.') ? part[..part.IndexOf('.')] : part) + "'";
        }
        return null;
    }

    /// <summary>Whether Windows takes the name <paramref name="part"/> for a device ("CON", "nul.txt", "COM1 .c").</summary>
    internal static bool IsDeviceName(ReadOnlySpan<char> part)
    {
        int dot = part.IndexOf('.');
        var stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ');
        return Reserved.GetAlternateLookup<ReadOnlySpan<char>>().Contains(stem);
    }

    /// <summary>Resolves an archive path under <paramref name="root"/>, guaranteeing containment.</summary>
    public static string Resolve(string root, string archivePath)
    {
        var err = Validate(archivePath);
        if (err is not null) throw new CorruptDataException($"Unsafe path '{archivePath}': {err}.");
        string fullRoot = Path.GetFullPath(root);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar)) fullRoot += Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(fullRoot, archivePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(fullRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new CorruptDataException($"Path '{archivePath}' escapes the destination.");
        return full;
    }
}

public enum OverwriteMode { Overwrite, Skip, Rename, Fail }

public sealed record ExtractOptions
{
    public OverwriteMode Overwrite { get; init; } = OverwriteMode.Rename;
    public bool RestoreTimes { get; init; } = true;
    public bool RestoreAttributes { get; init; } = true;
    public bool KeepBroken { get; init; }
    public int MaxParallelBlocks { get; init; } = Math.Max(1, Environment.ProcessorCount);
    public long MemoryBudget { get; init; } = MemoryBudgets.Default();
    /// <summary>While paused, no block is decoded and nothing is written: decoding stops at its next checkpoint, and
    /// each block waits before it starts and before its pieces are written.</summary>
    public PauseGate? Gate { get; init; }
    /// <summary>
    /// Maps an entry's archive path to its output path relative to the destination ("docs/a.txt" → "a.txt"); null
    /// leaves the entry out, and it is not counted anywhere. The result still goes through <see cref="PathSafety.Resolve"/>,
    /// so it cannot lead outside the destination. Null: every entry keeps its archive path.
    /// </summary>
    public Func<string, string?>? MapPath { get; init; }
    /// <summary>
    /// <see cref="OverwriteMode.Overwrite"/> only: called with the full path of an existing file once its replacement
    /// has been written and verified, just before it replaces the file. An exception from it fails that one file,
    /// which is then not replaced. May be called from several threads at once.
    /// </summary>
    public Action<string>? BeforeReplace { get; init; }
    /// <summary>The Mark-of-the-Web to give extracted files instead of the archive's own (tests).</summary>
    internal string? Zone { get; init; }
    /// <summary>Writes the Mark-of-the-Web instead of <see cref="Extractor.WriteZoneIdentifier"/> (tests).</summary>
    internal Func<string, string, string?>? ZoneWriter { get; init; }
    /// <summary>How names are compared when planning targets; null: as the file system does (case-insensitive on
    /// Windows and macOS). Tests set the case-insensitive rule on Linux.</summary>
    internal StringComparer? NameComparer { get; init; }
    /// <summary>Full paths an earlier pass of the same operation wrote (the second pass after "Extract anyway"): they
    /// count as written by this run, so a target equal to one of them gets a free name in every overwrite mode and is
    /// never replaced or skipped as existing.</summary>
    internal IReadOnlyCollection<string>? WrittenEarlier { get; init; }
    /// <summary>Called with the bytes of each piece of a file written (from several threads at once); an exception from
    /// it (a free-space check) stops the extraction.</summary>
    internal Action<long>? OnWritten { get; init; }
    /// <summary>Called with a block's frame number and the memory reserved for decoding it (tests).</summary>
    internal Action<int, long>? OnReserve { get; init; }
    /// <summary>Test: called before each piece of a file verified afterwards is hashed, with the size of the block it
    /// is in and the memory then counted (tests).</summary>
    internal Action<long, long>? OnVerifyPiece { get; init; }
    /// <summary>Test: the most bytes of file pieces held until the pieces before them are hashed; null: a quarter of
    /// <see cref="MemoryBudget"/>. A file that would hold more is verified afterwards, one block at a time.</summary>
    internal long? MaxPendingBytes { get; init; }
    /// <summary>Test: called with the bytes held after each change (tests).</summary>
    internal Action<long>? OnPending { get; init; }
}

/// <summary>
/// Progress of an extraction or test. When every selected file's size is known, BytesTotal is their total and BytesDone
/// counts the output bytes written or checked; .osa archives always know their sizes, so for them BytesTotal is the
/// selection's total and the last report has BytesDone equal to it. When a source does not know the total, BytesTotal
/// and FilesTotal are 0 and BytesDone counts archive bytes read so far. An empty selection reports (0, 0) once.
/// <see cref="CheckingPassword"/>: the password is being checked before anything is written (Current is then null); it
/// is a phase of its own, with the totals unchanged, and <see cref="CheckDone"/> of <see cref="CheckTotal"/> bytes of
/// the entry being checked (0 of 0 when that is not known).
/// </summary>
public sealed record ExtractProgress(long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string? Current,
    bool CheckingPassword = false, long CheckDone = 0, long CheckTotal = 0);

/// <param name="FilesFailed">Files not written because of damage, an I/O error, a replacement that was refused or a
/// name that was taken in <see cref="OverwriteMode.Fail"/>; unsafe paths are not among them (<see cref="SkippedUnsafe"/>).</param>
public sealed record ExtractResult(int FilesOk, int FilesFailed, int FilesSkipped, IReadOnlyList<string> Errors)
{
    /// <summary>Files written under another name than their own, because it was taken (by a file in the destination
    /// in <see cref="OverwriteMode.Rename"/>, or by another entry of this run in any mode); each is in <see cref="Renames"/>.</summary>
    public int Renamed { get; init; }
    /// <summary>Each renamed file: its archive path and the full path it was written to.</summary>
    public IReadOnlyList<ExtractRename> Renames { get; init; } = [];
    /// <summary>How many of <see cref="FilesFailed"/> are in blocks that need a newer version of Osmium (not damaged).</summary>
    public int FilesNeedingNewerVersion { get; init; }
    /// <summary>How many of <see cref="Errors"/> say that a block needs a newer version of Osmium (one per such block).</summary>
    public int NewerVersionErrors { get; init; }
    /// <summary>Problems that did not stop a file from being extracted: first what the reader found when opening the
    /// archive (<see cref="OsaReader.Warnings"/>, such as a spare copy that stood in for the file list; Test adds the
    /// comparison of the spare copies), then problems of single files, such as a Mark-of-the-Web that could not be written.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>Folder entries that could not be created; each is also in <see cref="Errors"/>.</summary>
    public int FoldersFailed { get; init; }
    /// <summary>Entries (files and folders) not extracted because their path is unsafe (<see cref="PathSafety"/>);
    /// each is also in <see cref="Errors"/>, and none is in <see cref="FilesFailed"/>.</summary>
    public int SkippedUnsafe { get; init; }
    /// <summary>Test: files that could not be checked within the memory budget (pieces that change block more often than
    /// the blocks kept in memory allow), which is not damage; each has a line in <see cref="Warnings"/>, and none is in
    /// <see cref="FilesOk"/> or <see cref="FilesFailed"/>.</summary>
    public int FilesNotChecked { get; init; }
    /// <summary>The files written and kept, in archive order, with the path each was written to (empty when testing).</summary>
    public IReadOnlyList<WrittenFile> Written { get; init; } = [];
}

/// <summary>A file extraction wrote: its entry and the full path it was written to (renamed when the name was taken).</summary>
public sealed record WrittenFile(ArchiveEntry Entry, string Path);

/// <summary>A file written under another name because its own was taken: "'<paramref name="ArchivePath"/>' was saved as
/// '<paramref name="WrittenPath"/>'".</summary>
public sealed record ExtractRename(string ArchivePath, string WrittenPath);

public static class MemoryBudgets
{
    public static long Default()
    {
        long avail = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (avail <= 0) avail = 8L << 30;
        return Math.Max(512L << 20, (long)(avail * 0.7) - (1L << 30));
    }
}

/// <summary>Extracts or tests archive contents. Blocks are decoded in parallel within a memory budget.</summary>
public static partial class Extractor
{
    private sealed class FileState(ArchiveEntry entry, string? target)
    {
        public ArchiveEntry Entry { get; } = entry;
        public string? Target { get; } = target;
        public string? PartPath { get; set; }
        /// <summary>The part file, open from its creation until it is verified: every write and the hash go through it.</summary>
        public Microsoft.Win32.SafeHandles.SafeFileHandle? Part;
        public int Remaining = entry.Segments.Count;
        public long[] SegmentFileOffsets { get; } = Offsets(entry);
        public bool Failed;
        public bool WriteFailed;                           // failed writing, not because of damage
        public bool Written;                               // verified and in place at Target
        public bool Done;                                  // completed: written, or failed and cleaned up
        public bool Replaces;                              // planned to replace a file that is in the destination
        public bool Renamed;                               // Target is not the entry's own name
        public XxHash128? Running;                       // test mode: incremental hash in file order
        public int NextSeg;
        public Dictionary<int, byte[]>? Pending;           // test mode: segments that arrived early
        public long PendingBytes;                          // test mode: their bytes
        public bool Deferred;                              // test mode: verified afterwards, one block at a time

        private static long[] Offsets(ArchiveEntry e)
        {
            var o = new long[e.Segments.Count];
            long acc = 0;
            for (int i = 0; i < o.Length; i++) { o[i] = acc; acc += e.Segments[i].Length; }
            return o;
        }
    }

    /// <summary>Extracts <paramref name="selection"/> (all entries when null) under <paramref name="destination"/>.</summary>
    public static ExtractResult Extract(OsaReader reader, string destination, Func<ArchiveEntry, bool>? selection,
        ExtractOptions? options, IProgress<ExtractProgress>? progress, CancellationToken ct) =>
        Run(reader, destination, selection, options ?? new(), progress, ct, test: false);

    /// <summary>Fully decodes everything and verifies every block and file hash without writing files. Damaged spare
    /// copies of the file list or header (<see cref="OsaReader.VerifySpareCopies"/>) are reported in Warnings.</summary>
    public static ExtractResult Test(OsaReader reader, IProgress<ExtractProgress>? progress, CancellationToken ct) =>
        Run(reader, null, null, new ExtractOptions(), progress, ct, test: true);

    /// <summary>Decodes and verifies the entries <paramref name="selection"/> accepts (all when null) without writing files.</summary>
    public static ExtractResult Test(OsaReader reader, Func<ArchiveEntry, bool>? selection, IProgress<ExtractProgress>? progress, CancellationToken ct) =>
        Test(reader, selection, new ExtractOptions(), progress, ct);

    /// <summary>As the overload without options, decoding within <paramref name="options"/>' memory budget and parallelism.</summary>
    public static ExtractResult Test(OsaReader reader, Func<ArchiveEntry, bool>? selection, ExtractOptions options,
        IProgress<ExtractProgress>? progress, CancellationToken ct) =>
        Run(reader, null, selection, options, progress, ct, test: true);

    /// <summary>
    /// The target of each of <paramref name="entries"/> (in index order) under <paramref name="root"/>, planned before
    /// anything is written (FORMAT §7): every entry is resolved and its own name reserved, then names are taken in index
    /// order, parents before children. An entry whose path cannot be resolved comes first, as
    /// <see cref="TargetNames.Outcome.Unsafe"/> with the reason. The checks before an extraction plan with this too, so
    /// they count exactly what the extraction writes.
    /// </summary>
    internal static List<(ArchiveEntry Entry, TargetNames.Target Target)> PlanTargets(string archivePath, string root,
        IReadOnlyList<ArchiveEntry> entries, Func<ArchiveEntry, string> outPath, ExtractOptions options)
    {
        var planned = new List<(ArchiveEntry, TargetNames.Target)>(entries.Count);
        var own = new Dictionary<ArchiveEntry, string>();
        foreach (var e in entries)
        {
            try { own[e] = PathSafety.Resolve(root, outPath(e)); }
            catch (CorruptDataException ex)
            {
                planned.Add((e, new TargetNames.Target(TargetNames.Outcome.Unsafe, null, false, false, ex.Message)));
            }
        }
        var planner = new TargetNames(root, options.NameComparer ?? TargetNames.DefaultComparer, own.Values, options.WrittenEarlier,
            TargetNames.FileIdentity(archivePath));
        foreach (var e in entries)
        {
            if (!own.TryGetValue(e, out var path)) continue;
            planned.Add((e, planner.Plan(path, e.IsDirectory, options.Overwrite, TargetNames.SpelledOtherwise(root, outPath(e), path))));
        }
        return planned;
    }

    private static ExtractResult Run(OsaReader reader, string? destination, Func<ArchiveEntry, bool>? selection,
        ExtractOptions options, IProgress<ExtractProgress>? progress, CancellationToken ct, bool test)
    {
        var errors = new ConcurrentQueue<string>();
        var entries = reader.Entries.Where(e => selection?.Invoke(e) ?? true).ToList();
        // Output paths relative to the destination: the archive's own, or what MapPath makes of them (null: left out).
        var mapped = new Dictionary<ArchiveEntry, string>();
        if (options.MapPath is { } map)
        {
            var kept = new List<ArchiveEntry>(entries.Count);
            foreach (var e in entries)
            {
                if (map(e.Path) is not { } p) continue;
                mapped[e] = p;
                kept.Add(e);
            }
            entries = kept;
        }
        var files = new List<FileState>();
        int skipped = 0, unsafePaths = 0, failedEarly = 0, foldersFailed = 0;
        var folders = new List<(ArchiveEntry Entry, string Path)>();
        var created = new List<string>(); // folders this run created, each after the folder it is in
        var names = options.NameComparer ?? TargetNames.DefaultComparer;
        string? root = test ? null : Path.GetFullPath(destination!);
        if (test) files.AddRange(entries.Where(e => !e.IsDirectory).Select(e => new FileState(e, null)));
        else
        {
            foreach (var (e, t) in PlanTargets(reader.Path, root!, entries, OutPath, options))
            {
                switch (t.Outcome)
                {
                    case TargetNames.Outcome.Skipped: skipped++; break;
                    case TargetNames.Outcome.Unsafe:
                        unsafePaths++;
                        errors.Enqueue($"{e.Path}: {t.Reason}");
                        break;
                    case TargetNames.Outcome.Failed:
                        failedEarly++;
                        errors.Enqueue($"{e.Path}: {t.Reason}");
                        break;
                    default:
                        if (e.IsDirectory) folders.Add((e, t.Path!));
                        else files.Add(new FileState(e, t.Path) { Replaces = t.Replaces, Renamed = t.Renamed });
                        break;
                }
            }
            // Nothing is written before this point. Folders: the destination, the folder entries, the files' folders.
            try { CreateFolder(root!, created); }
            catch
            {
                RemoveEmptyFolders(created); // the levels made before one failed
                throw;
            }
            foreach (var (e, path) in folders)
            {
                try { CreateFolder(path, created); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    foldersFailed++;
                    errors.Enqueue($"{e.Path}: {ex.Message}");
                }
            }
            files.RemoveAll(f =>
            {
                try { CreateFolder(Path.GetDirectoryName(f.Target!)!, created); return false; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failedEarly++;
                    errors.Enqueue($"{f.Entry.Path}: {ex.Message}");
                    return true;
                }
            });
        }

        // The archive's zone, read when it was opened (a rename of the open archive since does not lose it).
        string? zone = test ? null : options.Zone ?? reader.Zone.Text;
        var writeZone = options.ZoneWriter ?? WriteZoneIdentifier;
        var warnings = new ConcurrentQueue<string>();
        if (!test && options.Zone is null && reader.Zone.Warning is { } zoneWarning) warnings.Enqueue(zoneWarning);
        long total = files.Sum(f => f.Entry.Size);
        long done = 0;
        int filesDone = 0, ok = 0, failed = 0, notChecked = 0;
        var byFrame = new Dictionary<int, List<(FileState F, int Seg)>>();
        foreach (var f in files)
        {
            for (int i = 0; i < f.Entry.Segments.Count; i++)
            {
                int fr = f.Entry.Segments[i].Frame;
                if (!byFrame.TryGetValue(fr, out var list)) byFrame[fr] = list = [];
                list.Add((f, i));
            }
        }

        var budget = new MemoryGate(options.MemoryBudget);
        var fileLocks = new ConcurrentDictionary<FileState, object>();
        var newerFrames = new ConcurrentDictionary<int, bool>();
        // Encrypted archives: blocks whose GCM tag failed. Damage and a change look the same to AES-GCM, so each is damage
        // for its own files; when every block read fails, nothing is written and the archive is refused as one that only
        // claims to be encrypted.
        bool encrypted = reader.Header.Encrypted;
        var unauthenticated = new ConcurrentDictionary<int, bool>();
        int attempted = 0;
        bool finished = false;
        var pending = test ? new PendingBudget(options.MaxPendingBytes ?? options.MemoryBudget / 4, options.OnPending) : null;
        var deferred = new ConcurrentQueue<FileState>();
        void CompleteEmptyFiles()
        {
            foreach (var f in files.Where(f => f.Entry.Segments.Count == 0))
            {
                if (Complete(f, null)) ok++; else failed++;
                filesDone++;
            }
        }
        try
        {
            // Empty files complete immediately; in an encrypted archive once a block has authenticated.
            if (!encrypted) CompleteEmptyFiles();

            try
            {
                Parallel.ForEach(byFrame.Keys.OrderBy(k => k),
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelBlocks), CancellationToken = ct },
                    frame =>
                    {
                        options.Gate?.WaitIfPaused(ct);
                        Interlocked.Increment(ref attempted);
                        var info = reader.Blocks[frame];
                        // Every stage of the pipeline holds its whole output: reserve for the largest, which the descriptor
                        // records (a filter that expands, or a crafted descriptor, can make it larger than the block). More
                        // than the budget makes the block decode alone.
                        long need = Math.Min(options.MemoryBudget, SalvageRun.DecodeCharge(info.Descriptor, info.DecodeMemory + info.RawSize * 2));
                        options.OnReserve?.Invoke(frame, need);
                        using var lease = budget.Acquire(need, ct);
                        byte[]? raw = null;
                        try
                        {
                            raw = reader.ReadBlock(frame, new CodecContext { Token = ct, Gate = options.Gate });
                        }
                        catch (NewerVersionException ex)
                        {
                            errors.Enqueue(ex.Message); // names the block and what it needs; it is not damage
                            newerFrames[frame] = true;
                        }
                        catch (AuthenticationFailedException ex)
                        {
                            errors.Enqueue($"block {frame}: {ex.Message}");
                            unauthenticated[frame] = true;
                        }
                        catch (Exception ex) when (ex is not ModifiedArchiveException && ex is CorruptDataException or InvalidDataException or IOException)
                        {
                            errors.Enqueue($"block {frame}: {ex.Message}");
                        }
                        options.Gate?.WaitIfPaused(ct);
                        foreach (var (f, segIdx) in byFrame[frame])
                        {
                            var seg = f.Entry.Segments[segIdx];
                            lock (fileLocks.GetOrAdd(f, _ => new object()))
                            {
                                if (raw is null)
                                {
                                    // Once per file, by its path: the block's line above says why.
                                    if (!f.Failed) errors.Enqueue($"{f.Entry.Path}: not {(test ? "verified" : "extracted")}: {BlockProblem(frame)}");
                                    f.Failed = true;
                                    f.Pending = null;
                                    pending?.Release(f.PendingBytes);
                                    f.PendingBytes = 0;
                                }
                                else if (!f.Failed)
                                {
                                    WriteSegment(f, segIdx, raw.AsSpan((int)seg.Offset, (int)seg.Length), test, errors, root, pending);
                                    if (!test) options.OnWritten?.Invoke(seg.Length);
                                }
                                f.Remaining--;
                                Interlocked.Add(ref done, seg.Length);
                                if (f.Remaining == 0 && f.Deferred && !f.Failed) deferred.Enqueue(f); // verified afterwards
                                else if (f.Remaining == 0)
                                {
                                    bool good = Complete(f, null) && !f.Failed;
                                    if (good) Interlocked.Increment(ref ok); else Interlocked.Increment(ref failed);
                                    Interlocked.Increment(ref filesDone);
                                }
                            }
                        }
                        progress?.Report(new ExtractProgress(Interlocked.Read(ref done), total, filesDone, files.Count, null));
                    });
            }
            catch (AggregateException ae) when (ae.InnerExceptions.OfType<ModifiedArchiveException>().FirstOrDefault() is { } modified)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(modified); // never damage of one block
            }
            catch (AggregateException ae) when (ae.InnerExceptions.OfType<Osmium.Core.Archives.FreeSpaceException>().FirstOrDefault() is { } full)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(full); // the reserve must stay free: stop
            }
            if (encrypted && attempted > 0 && unauthenticated.Count == attempted) throw new ModifiedArchiveException();
            // Files whose early pieces would have held too much: hashed in file order now, one block decoded at a time.
            foreach (var f in deferred.OrderBy(f => f.Entry.Path, StringComparer.Ordinal))
            {
                bool? verified = VerifyInOrder(f);
                if (verified is null) notChecked++;
                else if (verified.Value && Complete(f, null)) ok++;
                else failed++;
                filesDone++;
            }
            if (encrypted) CompleteEmptyFiles();
            if (!unauthenticated.IsEmpty)
            {
                int n = files.Count(f => f.Entry.Segments.Any(s => unauthenticated.ContainsKey(s.Frame)));
                errors.Enqueue(n == 1
                    ? $"1 file {(test ? "did not verify" : "was not extracted")}: its data failed authentication (damaged or changed)."
                    : $"{n:N0} files {(test ? "did not verify" : "were not extracted")}: their data failed authentication (damaged or changed).");
            }
            finished = true;
        }
        finally
        {
            if (!test)
            {
                // Cancelled or failed: no partial file of this run stays, and no folder it created that is still empty.
                foreach (var f in files.Where(f => !f.Done)) Cleanup(f);
                if (!finished) RemoveEmptyFolders(created);
            }
        }

        if (!test) ApplyCreatedFolderMetadata(folders, created, names, options);
        progress?.Report(new ExtractProgress(total, total, filesDone, files.Count, null));
        var renamed = files.Where(f => f.Written && f.Renamed).ToList();
        return new ExtractResult(ok, failed + failedEarly, skipped, errors.ToList())
        {
            FoldersFailed = foldersFailed,
            FilesNotChecked = notChecked,
            FilesNeedingNewerVersion = newerFrames.IsEmpty ? 0 : files.Count(f => f.Entry.Segments.Any(s => newerFrames.ContainsKey(s.Frame))),
            NewerVersionErrors = newerFrames.Count,
            // What the reader found when opening (a spare copy that stood in for the file list…) comes first, so that
            // every caller showing the result shows it; Test adds the comparison of the spare copies.
            Warnings = [.. reader.Warnings.Concat(test ? reader.VerifySpareCopies() : []).Distinct(), .. warnings],
            SkippedUnsafe = unsafePaths,
            Written = [.. files.Where(f => f.Written).Select(f => new WrittenFile(f.Entry, f.Target!))],
            Renamed = renamed.Count,
            Renames = [.. renamed.Select(f => new ExtractRename(f.Entry.Path, f.Target!))],
        };

        string OutPath(ArchiveEntry e) => mapped.TryGetValue(e, out var p) ? p : e.Path;

        // Hashes a deferred file's pieces in file order. The blocks it uses are kept, the most recently used first,
        // within a quarter of the memory budget and found by number, so that pieces that change block decode each block
        // once when they fit, and a change of block costs the same however many are kept. Whatever they do, a file
        // decodes at most four times its size plus its blocks, or it is not checked (null): that is the memory limit's
        // doing, not damage.
        bool? VerifyInOrder(FileState f)
        {
            var hash = new XxHash128();
            var kept = new LinkedList<(int Frame, byte[] Raw, MemoryGate.Lease Lease)>(); // most recently used first
            var keptAt = new Dictionary<int, LinkedListNode<(int Frame, byte[] Raw, MemoryGate.Lease Lease)>>();
            long keptBytes = 0, keepAtMost = options.MemoryBudget / 4;
            long decoded = 0, mayDecode = 4 * (f.Entry.Size + f.Entry.Segments.Select(s => s.Frame).Distinct().Sum(k => reader.Blocks[k].RawSize));
            int rawFrame = -1;
            byte[]? raw = null;
            MemoryGate.Lease? passing = null; // a block too large to keep, counted while its pieces are hashed
            try
            {
                foreach (var seg in f.Entry.Segments)
                {
                    if (seg.Frame != rawFrame)
                    {
                        rawFrame = seg.Frame;
                        // The block the pieces leave is no longer held, counted or not, while the next one decodes.
                        raw = null;
                        passing?.Dispose();
                        passing = null;
                        if (keptAt.TryGetValue(seg.Frame, out var hit))
                        {
                            kept.Remove(hit);
                            kept.AddFirst(hit);
                            raw = hit.Value.Raw;
                        }
                        else
                        {
                            var info = reader.Blocks[seg.Frame];
                            if (decoded + info.RawSize > mayDecode)
                            {
                                warnings.Enqueue($"{f.Entry.Path}: not verified: its pieces change block too often to check within the memory limit; "
                                    + "test it again with more memory. This is not damage.");
                                return null;
                            }
                            decoded += info.RawSize;
                            long need = Math.Min(options.MemoryBudget, SalvageRun.DecodeCharge(info.Descriptor, info.DecodeMemory + info.RawSize * 2));
                            // Room for the decode: the blocks used longest ago are given back first.
                            while (kept.Count > 0 && keptBytes + need > options.MemoryBudget) Drop(kept.Last!);
                            options.OnReserve?.Invoke(seg.Frame, need);
                            var lease = budget.Acquire(need, ct);
                            try { raw = reader.ReadBlock(seg.Frame, new CodecContext { Token = ct }); }
                            catch
                            {
                                lease.Dispose();
                                throw;
                            }
                            if (raw.Length > keepAtMost) passing = lease.Keep(raw.Length);
                            else
                            {
                                while (kept.Count > 0 && keptBytes + raw.Length > keepAtMost) Drop(kept.Last!);
                                keptAt[seg.Frame] = kept.AddFirst((seg.Frame, raw, lease.Keep(raw.Length)));
                                keptBytes += raw.Length;
                            }
                        }
                    }
                    options.OnVerifyPiece?.Invoke(raw!.Length, budget.Used);
                    hash.Append(raw.AsSpan((int)seg.Offset, (int)seg.Length));
                }
            }
            catch (Exception ex) when (ex is not ModifiedArchiveException && ex is CorruptDataException or InvalidDataException or IOException)
            {
                errors.Enqueue($"{f.Entry.Path}: not verified: block {(rawFrame < 0 ? f.Entry.Segments[0].Frame : rawFrame)}: {ex.Message}");
                return false;
            }
            finally
            {
                passing?.Dispose();
                while (kept.Count > 0) Drop(kept.First!);
            }
            f.Running = hash;
            f.NextSeg = f.Entry.Segments.Count;
            return true;

            void Drop(LinkedListNode<(int Frame, byte[] Raw, MemoryGate.Lease Lease)> n)
            {
                keptBytes -= n.Value.Raw.Length;
                n.Value.Lease.Dispose();
                kept.Remove(n);
                keptAt.Remove(n.Value.Frame);
            }
        }

        string BlockProblem(int frame) =>
            newerFrames.ContainsKey(frame) ? $"block {frame} needs a newer version of Osmium"
            : unauthenticated.ContainsKey(frame) ? $"block {frame} failed authentication (damaged or changed)"
            : $"block {frame} is damaged";

        bool Complete(FileState f, byte[]? _)
        {
            try
            {
                UInt128 hash;
                if (test)
                {
                    if (f.Entry.Segments.Count == 0) hash = XxHash128.HashToUInt128([]);
                    else if (f.Failed) return false;
                    else if (f.Running is not null && f.NextSeg == f.Entry.Segments.Count) hash = f.Running.GetCurrentHashAsUInt128();
                    else { errors.Enqueue($"{f.Entry.Path}: internal error (incomplete reassembly)"); return false; }
                }
                else
                {
                    if (f.Failed) { Cleanup(f, keep: !f.WriteFailed); return false; }
                    if (f.Part is null) (f.PartPath, f.Part) = CreatePart(root!, f.Target!); // an empty file
                    hash = HashFile(f.Part);
                    f.Part.Dispose(); // verified: closed before the mark and the rename
                    f.Part = null;
                }
                if (hash != f.Entry.Hash)
                {
                    errors.Enqueue($"{f.Entry.Path}: content hash mismatch");
                    if (!test) Cleanup(f, keep: true);
                    return false;
                }
                if (!test)
                {
                    // Only a file planned to be replaced is: never another entry of this run, never a file of an
                    // earlier pass, and never a name that appeared while the files were written.
                    if (f.Replaces && options.BeforeReplace is { } beforeReplace && File.Exists(f.Target!))
                    {
                        try { beforeReplace(f.Target!); }
                        catch (OperationCanceledException)
                        {
                            Cleanup(f);
                            throw;
                        }
                        catch (Exception ex)
                        {
                            errors.Enqueue($"{f.Entry.Path}: {ex.Message}");
                            Cleanup(f);
                            return false;
                        }
                    }
                    // Mark-of-the-Web goes on the part file: it moves with the rename, so the file never exists without
                    // it, and it is in place before a ReadOnly attribute would make the stream unwritable.
                    if (zone is not null && writeZone(f.PartPath!, zone) is { } why) warnings.Enqueue(ZoneWarning(f.Entry.Path, why));
                    // The plan checked the folders for links; checked again now, as they may have changed since.
                    if (new FileInfo(f.PartPath!).LinkTarget is not null) throw new IOException("its part file was replaced by a link while it was written");
                    if (TargetNames.LinkOnTheWay(root!, f.Target!) is { } link) throw new IOException(link);
                    if (f.Replaces)
                    {
                        if (new FileInfo(f.Target!).LinkTarget is not null) warnings.Enqueue(LinkReplaced(f.Entry.Path));
                        Osmium.Core.IO.FileRetry.AllowReplace(f.Target!);
                    }
                    Osmium.Core.IO.FileRetry.Move(f.PartPath!, f.Target!, overwrite: f.Replaces, ct);
                    f.PartPath = null;
                    ApplyFileMetadata(f.Target!, f.Entry, options);
                    f.Written = true;
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Enqueue($"{f.Entry.Path}: {ex.Message}");
                if (!test) Cleanup(f);
                return false;
            }
            finally
            {
                f.Done = true;
            }
        }

        // Deletes the part file of an entry that did not complete; only ever one this run created. With KeepBroken, the
        // part of a file that failed verification (damage) stays.
        void Cleanup(FileState f, bool keep = false)
        {
            f.Part?.Dispose();
            f.Part = null;
            if (f.PartPath is null) return;
            if (keep && options.KeepBroken)
            {
                // A broken file that is kept holds bytes the archive chose, as a finished one does: it gets the mark too.
                if (zone is not null && writeZone(f.PartPath, zone) is { } why) warnings.Enqueue(ZoneWarning(f.Entry.Path, why));
                return;
            }
            try { File.Delete(f.PartPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            f.PartPath = null;
        }
    }

    /// <summary>
    /// Creates the part file of <paramref name="target"/> under a new random name and keeps it open: it never opens a
    /// file (or a link) that is already there, and refuses when a folder on the way from <paramref name="root"/> has
    /// become a link since the targets were planned. It is shared with nothing (never FileShare.Delete), so on Windows
    /// it cannot be deleted, renamed or replaced while it is open.
    /// </summary>
    internal static (string Path, Microsoft.Win32.SafeHandles.SafeFileHandle Handle) CreatePart(string root, string target)
    {
        if (TargetNames.LinkOnTheWay(root, target) is { } why) throw new IOException(why);
        string part = PartName(target);
        return (part, File.OpenHandle(part, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
    }

    /// <summary>XxHash128 of an open file's whole content, read through the handle.</summary>
    internal static UInt128 HashFile(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var h = new XxHash128();
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            int n;
            for (long at = 0; (n = RandomAccess.Read(handle, buffer, at)) > 0; at += n) h.Append(buffer.AsSpan(0, n));
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
        return h.GetCurrentHashAsUInt128();
    }

    /// <summary>Creates <paramref name="folder"/> and the folders above it that are missing, one level at a time,
    /// adding each one this call created to <paramref name="created"/> as soon as it is made, outermost first (so that
    /// a failure part of the way still leaves the levels made before it on the list). A level another program made
    /// meanwhile is not this run's and is never added.</summary>
    internal static void CreateFolder(string folder, List<string> created)
    {
        var missing = new List<string>();
        for (string? d = folder; d is not null && !Directory.Exists(d); d = Path.GetDirectoryName(d)) missing.Add(d);
        for (int i = missing.Count - 1; i >= 0; i--)
            if (MakeFolder(missing[i])) created.Add(missing[i]);
    }

    private static readonly AsyncLocal<Action<string>?> BeforeFolderSeam = new();

    /// <summary>For tests (this async flow only): called with each folder just before <see cref="MakeFolder"/> makes it,
    /// as another program could make it then.</summary>
    internal static Action<string>? BeforeFolderOverride { get => BeforeFolderSeam.Value; set => BeforeFolderSeam.Value = value; }

    /// <summary>
    /// Makes the one folder <paramref name="path"/>, whose parent exists. True when this call made it; false when a
    /// folder was there already (someone else's, never to be removed as this run's). A file in the way, or any other
    /// failure, throws as <see cref="Directory.CreateDirectory(string)"/> does.
    /// </summary>
    internal static bool MakeFolder(string path)
    {
        BeforeFolderOverride?.Invoke(path);
        bool made;
        int error;
        if (OperatingSystem.IsWindows())
        {
            const int AlreadyExists = 183;
            string full = Path.GetFullPath(path);
            if (full.Length >= 248 && !full.StartsWith(@"\\?\", StringComparison.Ordinal))
                full = full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
            made = CreateDirectoryW(full, 0);
            error = made ? 0 : Marshal.GetLastPInvokeError();
            if (error == AlreadyExists && Directory.Exists(path)) return false;
        }
        else
        {
            const int AlreadyExists = 17; // EEXIST on Linux and macOS
            made = mkdir(path, 0x1FF) == 0; // 0777, less the umask, as Directory.CreateDirectory does
            error = made ? 0 : Marshal.GetLastPInvokeError();
            if (error == AlreadyExists && Directory.Exists(path)) return false;
        }
        if (made) return true;
        // Not made: the system's own call gives the error in its usual words. Should it succeed after all, the folder
        // may be another program's, so it is not counted as this run's.
        Directory.CreateDirectory(path);
        return false;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectoryW(string path, nint security);

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int mkdir(string path, uint mode);

    /// <summary>Deletes the folders this run created that are empty, deepest first.</summary>
    internal static void RemoveEmptyFolders(List<string> created)
    {
        foreach (var d in created.OrderByDescending(d => d.Length))
        {
            try { if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Times and attributes of folder entries, only on folders this run created (a folder that was already there keeps
    /// its own), deepest first, after their contents. Never System or ReadOnly: on Windows either makes Explorer act on
    /// a desktop.ini in the folder, which an archive should not be able to turn on.
    /// </summary>
    internal static void ApplyCreatedFolderMetadata(List<(ArchiveEntry Entry, string Path)> folders, List<string> created, StringComparer names, ExtractOptions o)
    {
        var ours = new HashSet<string>(created, names);
        foreach (var (e, path) in folders.Where(f => ours.Contains(f.Path)).OrderByDescending(f => f.Path.Length))
        {
            // Each on its own: a time the file system refuses does not keep the attributes from being set.
            try { if (o.RestoreTimes && e.ModifiedUtc is { } m) Directory.SetLastWriteTimeUtc(path, m); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            try
            {
                if (o.RestoreAttributes && e.Attributes is { } a && OperatingSystem.IsWindows())
                    File.SetAttributes(path, (a & ~(FileAttributes.System | FileAttributes.ReadOnly)) | FileAttributes.Directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Test: the bytes of file pieces held until the pieces before them are hashed, across all files.</summary>
    private sealed class PendingBudget(long cap, Action<long>? report)
    {
        private long _held;

        /// <summary>Holds <paramref name="bytes"/> more, unless that would pass the cap.</summary>
        public bool TryHold(long bytes)
        {
            long held = Interlocked.Add(ref _held, bytes);
            if (held > cap)
            {
                Interlocked.Add(ref _held, -bytes);
                return false;
            }
            report?.Invoke(held);
            return true;
        }

        public void Release(long bytes) => report?.Invoke(Interlocked.Add(ref _held, -bytes));
    }

    private static void WriteSegment(FileState f, int segIdx, ReadOnlySpan<byte> data, bool test, ConcurrentQueue<string> errors, string? root,
        PendingBudget? pending)
    {
        if (test)
        {
            // Blocks decode in parallel, so segments can arrive out of file order: hash in order and park
            // early arrivals until their predecessors have been hashed. A file whose early pieces would pass the
            // bound lets go of them and is verified afterwards, one block at a time.
            if (f.Deferred) return;
            f.Running ??= new XxHash128();
            if (segIdx != f.NextSeg)
            {
                if (!pending!.TryHold(data.Length))
                {
                    f.Deferred = true;
                    f.Running = null;
                    f.Pending = null;
                    pending.Release(f.PendingBytes);
                    f.PendingBytes = 0;
                    return;
                }
                (f.Pending ??= [])[segIdx] = data.ToArray();
                f.PendingBytes += data.Length;
                return;
            }
            f.Running.Append(data);
            f.NextSeg++;
            while (f.Pending is not null && f.Pending.Remove(f.NextSeg, out var early))
            {
                f.Running.Append(early);
                f.NextSeg++;
                f.PendingBytes -= early.Length;
                pending!.Release(early.Length);
            }
            return;
        }
        try
        {
            // The first segment creates the part file (never one that is there already); the path is kept only then,
            // so that cleaning up never deletes a file this run did not create.
            if (f.Part is null) (f.PartPath, f.Part) = CreatePart(root!, f.Target!);
            RandomAccess.Write(f.Part, data, f.SegmentFileOffsets[segIdx]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            f.Failed = f.WriteFailed = true;
            errors.Enqueue($"{f.Entry.Path}: {ex.Message}");
        }
    }

    /// <summary>The longest file name the file systems take (UTF-16 units).</summary>
    internal const int MaxNameLength = 255;

    /// <summary>
    /// The temporary name a file is written under next to <paramref name="target"/>: its name, <paramref name="marker"/>
    /// and <paramref name="randomBytes"/> random bytes in hex. The name is cut short (whole characters) where the whole
    /// would pass 255 characters, so that a file whose own name has 237 to 255 characters, which is legal, still gets one;
    /// its extension is kept, so that a pattern such as "*.osa.partial-*" still matches.
    /// </summary>
    internal static string PartName(string target, string marker = ".osmium-part-", int randomBytes = 3) =>
        PartPrefix(target, marker, randomBytes * 2)
        + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(randomBytes)).ToLowerInvariant();

    /// <summary>What every <see cref="PartName"/> of <paramref name="target"/> with this marker and
    /// <paramref name="hexDigits"/> random digits starts with.</summary>
    internal static string PartPrefix(string target, string marker, int hexDigits)
    {
        string file = Path.GetFileName(target), dir = target[..(target.Length - file.Length)];
        int keep = Math.Clamp(MaxNameLength - marker.Length - hexDigits, 1, file.Length);
        if (keep == file.Length) return target + marker;
        // Cut before the extension when the extension leaves room for some of the name.
        string extension = Path.GetExtension(file);
        int stem = keep - extension.Length;
        if (extension.Length == 0 || stem < 1) (stem, extension) = (keep, "");
        if (stem > 1 && char.IsHighSurrogate(file[stem - 1])) stem--; // never half a character
        return dir + file[..stem] + extension + marker;
    }


    /// <summary>The Mark-of-the-Web of the Internet zone, given when the archive's own cannot be read or used.</summary>
    internal const string InternetZone = "[ZoneTransfer]\r\nZoneId=3\r\n";

    /// <summary>The most of an archive's Zone.Identifier that is copied; a longer one is replaced by <see cref="InternetZone"/>.</summary>
    internal const int MaxZoneBytes = 4096;

    /// <summary>
    /// Mark-of-the-Web: files extracted from a downloaded archive inherit its zone (Windows only). Read once, when the
    /// archive is opened, so a later rename or move of the open archive does not lose it. No stream (or a file system
    /// without streams): no mark. A stream that cannot be read (locked, access denied): <see cref="InternetZone"/> and a
    /// warning, never no mark. A stream longer than <see cref="MaxZoneBytes"/>, or without a [ZoneTransfer] ZoneId:
    /// <see cref="InternetZone"/>.
    /// </summary>
    internal static ZoneMark ReadZone(string archivePath) => OperatingSystem.IsWindows() ? ReadZone(archivePath + ":Zone.Identifier", null) : default;

    /// <summary><see cref="ReadZone(string)"/> from <paramref name="streamPath"/>, or by <paramref name="open"/> (tests).</summary>
    internal static ZoneMark ReadZone(string streamPath, Func<Stream>? open)
    {
        byte[] buffer = new byte[MaxZoneBytes + 1];
        int n = 0;
        try
        {
            using var s = open?.Invoke() ?? new FileStream(streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            for (int k; n < buffer.Length && (k = s.Read(buffer, n, buffer.Length - n)) > 0;) n += k;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or NotSupportedException || NoStreams(ex))
        {
            return default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ZoneMark(InternetZone,
                $"the archive's mark that it came from the internet could not be read ({ex.Message.TrimEnd('.')}), so every extracted file gets the Internet-zone mark");
        }
        if (n > MaxZoneBytes) return new ZoneMark(InternetZone, null);
        string text = System.Text.Encoding.UTF8.GetString(buffer, 0, n);
        return System.Text.RegularExpressions.Regex.IsMatch(text, @"(?ms)^\s*\[ZoneTransfer\]\s*$.*^\s*ZoneId\s*=\s*\d+\s*$")
            ? new ZoneMark(text, null) : new ZoneMark(InternetZone, null);

        // A file system without alternate streams (FAT, some network shares): ERROR_INVALID_FUNCTION or _PARAMETER, or
        // ERROR_INVALID_NAME for the ':' in the name.
        static bool NoStreams(Exception e) => (unchecked((uint)e.HResult) & 0xFFFF0000u) == 0x80070000u && (e.HResult & 0xFFFF) is 1 or 87 or 123;
    }

    /// <summary>
    /// Gives a file the Mark-of-the-Web. A read-only file refuses a new stream, so its ReadOnly attribute is cleared for
    /// the write and then restored. Returns why the mark could not be written, or null.
    /// </summary>
    internal static string? WriteZoneIdentifier(string path, string zone)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            bool readOnly = attributes.HasFlag(FileAttributes.ReadOnly);
            if (readOnly) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            try
            {
                File.WriteAllText(path + ":Zone.Identifier", zone);
            }
            finally
            {
                if (readOnly) File.SetAttributes(path, attributes);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return ex.Message;
        }
    }

    /// <summary>The warning for a file written in Overwrite mode where a link was: the link was replaced, not its target.</summary>
    internal static string LinkReplaced(string path) =>
        $"{path}: a link was in its place; the link itself was replaced, not the file it points to";

    /// <summary>The warning for a file that came from a downloaded archive but could not be marked as such.</summary>
    internal static string ZoneWarning(string path, string why) =>
        $"{path}: the mark that it came from the internet (Mark-of-the-Web) could not be written ({why.TrimEnd('.')}); treat it as downloaded";

    internal static string UniqueName(string target)
    {
        string dir = Path.GetDirectoryName(target)!, stem = Path.GetFileNameWithoutExtension(target), ext = Path.GetExtension(target);
        for (int i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// <summary>
    /// The stored times and attributes of an extracted file, each on its own (a time the file system refuses does not
    /// keep ReadOnly or Hidden from being set). Never System: with Hidden it makes a file Explorer hides even from
    /// those who show hidden files, and in a folder Explorer customises it is how a desktop.ini is read.
    /// </summary>
    internal static void ApplyFileMetadata(string path, ArchiveEntry e, ExtractOptions o)
    {
        if (o.RestoreTimes)
        {
            try { if (e.ModifiedUtc is { } m) File.SetLastWriteTimeUtc(path, m); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            try { if (e.CreatedUtc is { } c && OperatingSystem.IsWindows()) File.SetCreationTimeUtc(path, c); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        try
        {
            if (o.RestoreAttributes && e.Attributes is { } a && OperatingSystem.IsWindows())
            {
                a &= ~FileAttributes.System;
                File.SetAttributes(path, a == 0 ? FileAttributes.Normal : a);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>The Mark-of-the-Web extracted files get: its text (null: none) and why it is not the archive's own, when
/// that could not be read.</summary>
internal readonly record struct ZoneMark(string? Text, string? Warning);

/// <summary>A byte-weighted semaphore. A single request larger than the capacity is admitted alone.</summary>
public sealed class MemoryGate(long capacity)
{
    private readonly object _lock = new();
    private long _used;

    public long Capacity => capacity;
    public long Used { get { lock (_lock) return _used; } }

    public Lease Acquire(long bytes, CancellationToken ct)
    {
        bytes = Math.Max(0, bytes);
        lock (_lock)
        {
            while (_used > 0 && _used + bytes > capacity)
            {
                ct.ThrowIfCancellationRequested();
                Monitor.Wait(_lock, 200);
            }
            _used += bytes;
        }
        return new Lease(this, bytes);
    }

    /// <summary>Takes <paramref name="bytes"/> only if they fit the capacity now, without waiting.</summary>
    public bool TryAcquire(long bytes, out Lease lease)
    {
        bytes = Math.Max(0, bytes);
        lock (_lock)
        {
            if (_used + bytes > capacity) { lease = default; return false; }
            _used += bytes;
        }
        lease = new Lease(this, bytes);
        return true;
    }

    private void Release(long bytes)
    {
        lock (_lock)
        {
            _used -= bytes;
            Monitor.PulseAll(_lock);
        }
    }

    public readonly struct Lease(MemoryGate gate, long bytes) : IDisposable
    {
        public void Dispose() => gate?.Release(bytes);

        /// <summary>Gives back all of this lease but <paramref name="keep"/> bytes and returns the lease for those. Dispose
        /// the returned lease, not this one.</summary>
        public Lease Keep(long keep)
        {
            keep = Math.Clamp(keep, 0, bytes);
            gate?.Release(bytes - keep);
            return new Lease(gate!, keep);
        }
    }
}
