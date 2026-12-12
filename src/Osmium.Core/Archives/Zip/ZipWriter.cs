using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Hashing;
using Osmium.Core.IO;
using Osmium.Core.Planning;

namespace Osmium.Core.Archives.Zip;

/// <summary>Test seams of <see cref="ZipWriter"/>; never set outside tests.</summary>
internal sealed record ZipTestHooks
{
    /// <summary>Wraps the decompressed stream of each file entry (by its name in the ZIP) while the written file is
    /// checked, so that a test can change a byte the check must catch.</summary>
    public Func<string, Stream, Stream>? VerifyStreamFilter { get; init; }
    /// <summary>Called with a source file's full path once its bytes are copied, before it is checked for changes.</summary>
    public Action<string>? AfterRead { get; init; }
    /// <summary>Called with a source file's full path and the bytes read from it so far, after each chunk is read.</summary>
    public Action<string, long>? AfterChunk { get; init; }
    /// <summary>Called with the written ZIP, open for reading and writing, before it is checked (to change a byte).</summary>
    public Action<FileStream>? BeforeVerify { get; init; }
    /// <summary>Report every progress step instead of at most every 100 ms.</summary>
    public bool EveryProgressStep { get; init; }
}

/// <summary>
/// The body of <see cref="ZipCreator.CreateAsync"/>: writes a ZIP to a partial file next to the output, reads it back
/// and checks every entry, and only then moves it into place. A source that changes while it is read is left out and
/// the ZIP is written again without it, so the ZIP never holds a copy that matches no version of its source.
/// </summary>
internal static class ZipWriter
{
    private const int ChunkSize = 1 << 20;
    private const int MaxRestarts = 2;

    /// <summary>Extensions (lower case, no dot) of files that are compressed already: stored as they are.</summary>
    internal static readonly IReadOnlySet<string> StoredExtensions = new HashSet<string>(StringComparer.Ordinal)
    {
        "jpg", "jpeg", "png", "gif", "webp", "heic", "heif", "avif", "jxl", "mp3", "m4a", "aac", "ogg", "opus", "flac",
        "mp4", "m4v", "mov", "mkv", "webm", "avi", "wmv", "zip", "7z", "rar", "gz", "tgz", "bz2", "xz", "zst", "lz",
        "lzma", "cab", "jar", "apk", "docx", "xlsx", "pptx", "odt", "ods", "odp", "epub", "woff", "woff2",
        "osa", "tbz", "tbz2", "txz", "tzst", "br", "lz4",
    };

    /// <summary>A file of exactly this many bytes cannot be written correctly: System.IO.Compression puts the ZIP64
    /// marker 0xFFFFFFFF in its size fields without the ZIP64 sizes that a reader then looks for.</summary>
    private const long SentinelLength = uint.MaxValue;

    private const string PartMarker = ".partial-";
    private const int PartRandomBytes = 16;

    /// <summary>The earliest and latest times a ZIP entry can carry (the DOS date range, local time).</summary>
    internal static readonly DateTime EarliestTime = new(1980, 1, 1, 0, 0, 0), LatestTime = new(2107, 12, 31, 23, 59, 58);

    private static bool IgnoreCase => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    private static StringComparison PathComparison => IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>One entry of the ZIP: a folder ("dir/") or a file, in the order they are written.</summary>
    private sealed record Item(string Name, SourceFile? File, SourceDir? Dir);

    /// <summary>A file entry as written: what the check after writing compares it with.</summary>
    private sealed record WrittenFile(string Name, long Length, uint Crc, bool Stored);

    /// <summary>A file whose entry was started but must not stay: it changed (<c>Reason</c> null) or failed while read.</summary>
    private sealed record Failure(string Path, string? Reason);

    public static ZipResult Write(ScanResult scan, ZipOptions o, ZipTestHooks? hooks, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(o);
        if (!Enum.IsDefined(o.Level)) throw new ArgumentOutOfRangeException(nameof(o), $"{o.Level} is not a compression level.");
        ct.ThrowIfCancellationRequested();
        string output = Path.GetFullPath(o.OutputPath);
        string folder = Path.GetDirectoryName(output) ?? throw new IOException($"'{output}' is not a file path.");
        foreach (var d in scan.Dirs)
            if (IsUnder(output, d.FullPath))
                throw new IOException("The ZIP file cannot be saved inside a folder that is being compressed.");
        if (Directory.Exists(output)) throw new IOException($"'{output}' is a folder.");
        if (!o.Overwrite && File.Exists(output)) throw new IOException($"'{output}' already exists.");

        string partialPrefix = Container.Extractor.PartPrefix(output, PartMarker, PartRandomBytes * 2);
        var nameWarnings = new List<string>();
        var self = new List<string>();
        string? outputId = File.Exists(output) ? Container.TargetNames.FileIdentity(output) : null;
        var items = Items(scan, output, partialPrefix, nameWarnings, self, out int namesLeftOut);
        if (self.Count > 0 && items.Count == 0) throw OnlyItself(output);
        var unreadable = new List<(string Path, string Reason)>();
        var changed = new List<string>();
        var stale = new List<string>(); // changed after the scan, caught when opened: never read
        var leftOut = new HashSet<string>(IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var progress = new Reporter(o.Progress, hooks?.EveryProgressStep == true);
        var createdFolders = new List<string>();
        string? partial = null;
        bool committed = false;
        try
        {
            Container.Extractor.CreateFolder(folder, createdFolders);
            for (int pass = 0; ; pass++)
            {
                var kept = items.Where(i => i.File is null || !leftOut.Contains(i.File.FullPath)).ToList();
                // A new name for every pass; only a file this run created is ever deleted.
                string name = Container.Extractor.PartName(output, PartMarker, PartRandomBytes);
                using var fs = new FileStream(name, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16);
                partial = name;
                if (new FileInfo(partial).LinkTarget is not null) throw new IOException($"'{partial}' is a link; nothing is written through it.");
                var (written, failed) = WritePass(fs, kept, o, hooks, unreadable, stale, self, outputId, progress, ct);
                foreach (var (path, _) in unreadable) leftOut.Add(path);
                foreach (var path in stale) leftOut.Add(path);
                foreach (var path in self) leftOut.Add(path);
                if (failed.Count > 0)
                {
                    // An entry cannot be taken out of a ZIP being written: start again without these files.
                    fs.Dispose();
                    File.Delete(partial);
                    partial = null;
                    foreach (var f in failed)
                    {
                        leftOut.Add(f.Path);
                        if (f.Reason is null) changed.Add(f.Path);
                        else unreadable.Add((f.Path, f.Reason));
                    }
                    if (pass == MaxRestarts) throw Changed(failed);
                    continue;
                }
                var final = kept.Where(i => i.File is null || !leftOut.Contains(i.File.FullPath)).ToList();
                if (final.Count == 0 && self.Count > 0) throw OnlyItself(output);
                fs.Flush(flushToDisk: true);
                hooks?.BeforeVerify?.Invoke(fs);
                if (o.Verify) Verify(fs, final, written, o, hooks, progress, ct);
                long length = fs.Length;
                fs.Dispose();
                var warnings = new List<string>([.. scan.Skipped, .. self.Select(p => $"{p}: it is the ZIP file being written, so it was left out"),
                    .. nameWarnings, .. unreadable.Select(u => $"{u.Path}: {u.Reason.TrimEnd('.')}"),
                    .. stale.Select(c => $"{c}: it changed after it was scanned, so it was left out"),
                    .. changed.Select(c => $"{c}: it changed while it was being read, so it was left out")]);
                // An existing file is never replaced by a ZIP that lacks some of what was asked for, or that holds no
                // file (the output itself among the inputs is not missing: it is the file being replaced).
                int missing = scan.Skipped.Count + unreadable.Count + namesLeftOut + stale.Count + changed.Count;
                if (o.Overwrite && !o.AllowPartial && (missing > 0 || written.Count == 0) && File.Exists(output))
                    throw KeptExisting(output, missing, warnings);
                if (new FileInfo(partial).LinkTarget is not null) throw new IOException($"'{partial}' was replaced by a link while it was written.");
                if (o.Overwrite) FileRetry.AllowReplace(output);
                FileRetry.Move(partial, output, overwrite: o.Overwrite, ct);
                committed = true;
                long bytes = written.Sum(w => w.Length);
                progress.Report(bytes, bytes, written.Count, written.Count, null, force: true, o.Verify ? ZipPhase.Verifying : ZipPhase.Writing);
                return new ZipResult
                {
                    OutputPath = output,
                    FilesWritten = written.Count,
                    FilesStored = written.Count(w => w.Stored),
                    FilesDeflated = written.Count(w => !w.Stored),
                    LeftOutUnreadable = unreadable.Count + namesLeftOut,
                    LeftOutChanged = stale.Count + changed.Count,
                    LeftOutSkipped = scan.Skipped.Count + self.Count,
                    BytesIn = bytes,
                    BytesOut = length,
                    Warnings = warnings,
                };
            }
        }
        finally
        {
            if (!committed)
            {
                if (partial is not null) TryDelete(partial);
                for (int i = createdFolders.Count - 1; i >= 0; i--) TryDeleteEmptyFolder(createdFolders[i]);
            }
        }
    }

    private static IOException OnlyItself(string output) =>
        new($"Nothing is left to put in '{output}': the only input is that ZIP file itself.");

    /// <summary>The existing output was kept because the new ZIP lacks files (or holds none).</summary>
    private static IOException KeptExisting(string output, int missing, List<string> warnings)
    {
        string why = missing == 0 ? "the new ZIP file would hold no file"
            : missing == 1 ? "1 file would be left out of the new ZIP file" : $"{missing:N0} files would be left out of the new ZIP file";
        string list = string.Concat(warnings.Take(20).Select(w => Environment.NewLine + "  " + w))
            + (warnings.Count > 20 ? $"{Environment.NewLine}  and {warnings.Count - 20:N0} more" : "");
        return new IOException($"'{output}' was kept: {why}.{list}");
    }

    /// <summary>
    /// Folders and files in name order ("dir/" before what it holds), without the output (added to
    /// <paramref name="self"/>) and partial files, and without those whose name a ZIP file cannot hold safely
    /// (<see cref="ZipSources.CheckName"/>): one warning for each such name, which covers everything in a folder left
    /// out; <paramref name="filesLeftOut"/> counts the files. Names that differ only in case get a warning.
    /// </summary>
    private static List<Item> Items(ScanResult scan, string output, string partialPrefix, List<string> warnings, List<string> self, out int filesLeftOut)
    {
        var items = new List<Item>(scan.Files.Count + scan.Dirs.Count);
        var refused = new HashSet<string>(StringComparer.Ordinal);
        int left = 0;
        foreach (var d in scan.Dirs.OrderBy(d => d.RelPath, StringComparer.Ordinal))
        {
            string name = d.RelPath.TrimEnd('/');
            if (!Refused(name, d.FullPath, folder: true)) items.Add(new Item(name + "/", null, d));
        }
        foreach (var f in scan.Files)
        {
            string full = Path.GetFullPath(f.FullPath);
            if (string.Equals(full, output, PathComparison)) { self.Add(f.FullPath); continue; }
            if (full.StartsWith(partialPrefix, PathComparison)) continue;
            if (Refused(f.RelPath, f.FullPath, folder: false)) left++;
            else items.Add(new Item(f.RelPath, f, null));
        }
        items.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        filesLeftOut = left;
        // Kept, as they are distinct here; on Windows and macOS they extract to one file, or one folder.
        foreach (var same in items.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            warnings.Add($"{string.Join(", ", same.Select(i => $"'{i.Name}'"))}: these names differ only in case, so on Windows and macOS they extract to the same {(same.Key.EndsWith('/') ? "folder" : "file")}");
        return items;

        bool Refused(string name, string fullPath, bool folder)
        {
            if (ZipSources.CheckName(name, folder) is not { } problem) return false;
            string at = name[..problem.Length];
            if (!refused.Add(at)) return true;
            // Name the file or folder whose name is at fault: fullPath, or the folder above it that the part names.
            string path = fullPath;
            for (int i = problem.Length; i < name.Length; i++)
                if (name[i] == '/') path = Path.GetDirectoryName(path) ?? path;
            bool all = folder || problem.Length < name.Length;
            warnings.Add($"{path}: its name cannot go into a ZIP file safely ({problem.Reason}), so it was left out{(all ? " with everything in it" : "")}");
            return true;
        }
    }

    /// <summary>
    /// Writes the items until one fails. Returns the file entries written and the file whose entry was started but
    /// that changed or failed while it was read (the pass stops there: the ZIP is written again without it); files
    /// that cannot be opened at all, or that are no longer the scanned file, are left out and added to
    /// <paramref name="unreadable"/>, those no longer of their scanned length and last-write time to
    /// <paramref name="stale"/>, and the
    /// output itself, reached by another path, to <paramref name="self"/>. No file is read past its scanned length.
    /// </summary>
    private static (List<WrittenFile> Written, List<Failure> Failed) WritePass(FileStream fs, List<Item> items, ZipOptions o,
        ZipTestHooks? hooks, List<(string Path, string Reason)> unreadable, List<string> stale, List<string> self, string? outputId, Reporter progress,
        CancellationToken ct)
    {
        var written = new List<WrittenFile>();
        var failed = new List<Failure>();
        int filesTotal = items.Count(i => i.File is not null);
        long bytesTotal = items.Sum(i => i.File?.Size ?? 0), bytesDone = 0;
        SourceFile? current = null;
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var item in items)
            {
                if (failed.Count > 0) break;
                o.Gate?.WaitIfPaused(ct);
                ct.ThrowIfCancellationRequested();
                if (item.Dir is { } dir)
                {
                    zip.CreateEntry(item.Name, CompressionLevel.NoCompression).LastWriteTime = ZipTime(dir.ModifiedUtc);
                    continue;
                }
                var src = current = item.File!;
                progress.Report(bytesDone, bytesTotal, written.Count, filesTotal, item.Name, force: false);
                FileStream? input;
                long lengthBefore;
                DateTime timeBefore;
                try
                {
                    // Never through a link that has taken the file's place since the scan, and never a pipe or a device.
                    input = ZipSources.Open(src.FullPath, item.Name, out string? refusal);
                    if (input is null)
                    {
                        Unreadable(refusal!);
                        continue;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Unreadable(e.Message);
                    continue;
                }
                using (input)
                {
                    try
                    {
                        // What was opened, by its handle: the output itself under another path, or another file than
                        // the scan saw (a folder on the way swapped for a link and back) is not read.
                        string? id = outputId is null ? null : Container.TargetNames.FileIdentity(input.SafeFileHandle);
                        if (id is not null && id == outputId)
                        {
                            self.Add(src.FullPath);
                            TakeOff();
                            continue;
                        }
                        if (NotTheScannedFile(input, src) is { } why) { Unreadable(why); continue; }
                        lengthBefore = RandomAccess.GetLength(input.SafeFileHandle);
                        timeBefore = File.GetLastWriteTimeUtc(input.SafeFileHandle);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Unreadable(e.Message);
                        continue;
                    }
                    // Changed since the scan (in size or last-write time): left out before its entry is started, so
                    // the pass goes on.
                    if (lengthBefore != src.Size || timeBefore != src.ModifiedUtc)
                    {
                        stale.Add(src.FullPath);
                        TakeOff();
                        continue;
                    }
                    if (lengthBefore == SentinelLength)
                    {
                        Unreadable("it is exactly 4,294,967,295 bytes long, a size this ZIP writer cannot record correctly; use an .osa archive for it");
                        continue;
                    }
                    // A file of 4 GiB or more is never stored: its size cannot go in its local header ahead of the data
                    // here, and a stored entry ended only by a data descriptor cannot be read from the start of the ZIP.
                    bool huge = lengthBefore > uint.MaxValue;
                    bool byType = !huge && o.StoreCompressedTypes && StoredExtensions.Contains(Path.GetExtension(src.RelPath).TrimStart('.').ToLowerInvariant());
                    var level = byType ? CompressionLevel.NoCompression
                        : huge && o.Level == CompressionLevel.NoCompression ? CompressionLevel.Fastest : o.Level;
                    bool stored = level == CompressionLevel.NoCompression;
                    var entry = zip.CreateEntry(item.Name, level);
                    entry.LastWriteTime = ZipTime(timeBefore);
                    var crc = new Crc32();
                    long read = 0;
                    string? readError = null;
                    using (var es = entry.Open())
                    {
                        // Never past the scanned length: a file that grows meanwhile is caught by its length after.
                        while (read < lengthBefore)
                        {
                            int n;
                            try { n = input.Read(buffer, 0, (int)Math.Min(ChunkSize, lengthBefore - read)); }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { readError = e.Message; break; }
                            if (n == 0) break;
                            crc.Append(buffer.AsSpan(0, n));
                            es.Write(buffer, 0, n);
                            read += n;
                            bytesDone += n;
                            hooks?.AfterChunk?.Invoke(src.FullPath, read);
                            o.Gate?.WaitIfPaused(ct);
                            ct.ThrowIfCancellationRequested();
                            progress.Report(bytesDone, bytesTotal, written.Count, filesTotal, item.Name, force: false);
                        }
                    }
                    if (readError is not null) { failed.Add(new Failure(src.FullPath, readError)); continue; }
                    hooks?.AfterRead?.Invoke(src.FullPath);
                    try
                    {
                        long lengthAfter = RandomAccess.GetLength(input.SafeFileHandle);
                        DateTime timeAfter = File.GetLastWriteTimeUtc(input.SafeFileHandle);
                        if (read != lengthBefore || lengthAfter != lengthBefore || timeAfter != timeBefore) { failed.Add(new Failure(src.FullPath, null)); continue; }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        failed.Add(new Failure(src.FullPath, e.Message));
                        continue;
                    }
                    written.Add(new WrittenFile(item.Name, read, crc.GetCurrentHashAsUInt32(), stored));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return (written, failed);

        // A file that is not read at all is taken off the totals, so that the pass still ends at 100 %.
        void TakeOff()
        {
            filesTotal--;
            bytesTotal -= current!.Size;
        }

        void Unreadable(string why)
        {
            unreadable.Add((current!.FullPath, why));
            TakeOff();
        }
    }

    /// <summary>Why the open <paramref name="input"/> is not the file the scan saw at its path, or null: another file
    /// id, where the scan recorded one (Linux); elsewhere another creation time, read from the handle as the scan read
    /// it from the file (Linux keeps no stable creation time).</summary>
    private static string? NotTheScannedFile(FileStream input, SourceFile src)
    {
        const string Replaced = "it was replaced by another file after it was scanned, so it was left out";
        if (src.FileId is { } id) return FileStat.TryStat(input.SafeFileHandle, out var st) && st.Id != id ? Replaced : null;
        if (!OperatingSystem.IsLinux() && File.GetCreationTimeUtc(input.SafeFileHandle) != src.CreatedUtc) return Replaced;
        return null;
    }

    /// <summary>Reads the ZIP back: the same entries in the same order, and every file's content with the CRC-32 and
    /// length it had when read from its source, which the ZIP must also have stored.</summary>
    private static void Verify(FileStream fs, List<Item> items, List<WrittenFile> written, ZipOptions o, ZipTestHooks? hooks,
        Reporter progress, CancellationToken ct)
    {
        fs.Position = 0;
        var files = written.ToDictionary(w => w.Name, StringComparer.Ordinal);
        long total = written.Sum(w => w.Length), done = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        string current = "its file list";
        try
        {
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true);
            var entries = zip.Entries;
            if (entries.Count != items.Count) throw NotVerified(current);
            for (int i = 0; i < items.Count; i++)
            {
                var e = entries[i];
                current = items[i].Name;
                if (e.FullName != items[i].Name) throw NotVerified(current);
                if (items[i].File is null)
                {
                    if (e.Length != 0) throw NotVerified(current);
                    continue;
                }
                if (!files.TryGetValue(e.FullName, out var w) || e.Length != w.Length || e.Crc32 != w.Crc) throw NotVerified(current);
                var crc = new Crc32();
                long length = 0;
                using (var raw = e.Open())
                using (var s = hooks?.VerifyStreamFilter?.Invoke(e.FullName, raw) ?? raw)
                {
                    int n;
                    while ((n = s.Read(buffer, 0, ChunkSize)) > 0)
                    {
                        crc.Append(buffer.AsSpan(0, n));
                        length += n;
                        done += n;
                        o.Gate?.WaitIfPaused(ct);
                        ct.ThrowIfCancellationRequested();
                        progress.Report(done, total, written.Count, written.Count, null, force: false, ZipPhase.Verifying);
                    }
                }
                if (length != w.Length || crc.GetCurrentHashAsUInt32() != w.Crc) throw NotVerified(current);
            }
            // The local headers too: readers that read the ZIP from its start rely on them, not on the central directory.
            if (ZipHeaders.FirstMismatch(fs) is { } bad) throw NotVerified(bad);
        }
        catch (InvalidDataException e) when (!e.Message.StartsWith(NotVerifiedText, StringComparison.Ordinal))
        {
            throw NotVerified(current, e);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private const string NotVerifiedText = "The ZIP file did not verify: ";

    private static InvalidDataException NotVerified(string entry, Exception? inner = null) => new($"{NotVerifiedText}{entry}.", inner);

    /// <summary>The third time files change while they are read, the ZIP is not written at all.</summary>
    private static SourceChangedException Changed(List<Failure> failed)
    {
        var paths = failed.Select(f => f.Path).ToList();
        string names = string.Join("', '", paths.Take(10)) + (paths.Count > 10 ? $"' and {paths.Count - 10:N0} more '" : "");
        string why = failed.Any(f => f.Reason is not null) ? "could not be read to the end or changed while the ZIP file was written"
            : paths.Count == 1 ? "changed while it was being read" : "changed while they were being read";
        return new SourceChangedException(names, why + ", three times in a row");
    }

    /// <summary>The entry time for a UTC file time: local time, as ZIP stores it, kept within the range ZIP can hold.</summary>
    internal static DateTimeOffset ZipTime(DateTime utc)
    {
        var local = utc.Kind == DateTimeKind.Local ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();
        var clock = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (clock < EarliestTime) clock = EarliestTime;
        if (clock > LatestTime) clock = LatestTime;
        var offset = TimeZoneInfo.Local.GetUtcOffset(clock);
        return new DateTimeOffset(clock, TimeSpan.FromMinutes(Math.Round(offset.TotalMinutes)));
    }

    /// <summary>Calls the progress callback at most every 100 ms, and whenever forced.</summary>
    private sealed class Reporter(Action<ZipProgress>? callback, bool everyStep)
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
        private long _last = long.MinValue;

        public void Report(long done, long total, int files, int filesTotal, string? current, bool force, ZipPhase phase = ZipPhase.Writing)
        {
            if (callback is null) return;
            long now = Stopwatch.GetTimestamp();
            if (!force && !everyStep && _last != long.MinValue && Stopwatch.GetElapsedTime(_last, now) < Interval) return;
            _last = now;
            callback(new ZipProgress(done, total, files, filesTotal, current, phase));
        }
    }

    private static bool IsUnder(string path, string folder)
    {
        string f = Path.GetFullPath(folder);
        if (!f.EndsWith(Path.DirectorySeparatorChar)) f += Path.DirectorySeparatorChar;
        return path.StartsWith(f, PathComparison);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteEmptyFolder(string folder)
    {
        try { if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
