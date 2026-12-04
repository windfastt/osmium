using System.Globalization;
using Osmium.Core.Container;
using Osmium.Core.IO;
using Osmium.Core.Text;

namespace Osmium.Core.Archives.Foreign;

/// <summary>
/// The only way an entry of a foreign archive reaches the disk. For each entry, in archive order: normalise and
/// refuse unsafe names, map the characters Windows does not allow, never create or follow a link (a TAR hard link
/// to a file this run wrote becomes a copy), refuse devices and other special entries, then plan the target with the
/// same rules as .osa extraction (<see cref="TargetNames"/>, here always case-insensitive): never through a link already
/// in the destination, a free name that nothing else uses for a collision inside the run, with an earlier pass, or with
/// a file the system finds under another spelling (a short 8.3 name), and the overwrite mode for files that were
/// already there; at most <see cref="MaxCopiesOfOneName"/> files of one name. The link check runs again just before
/// the part file is made and before it is moved. Write to a part file through the limit counters and the format's
/// checks, then give it the Mark-of-the-Web, move it into place and set its time and only
/// its ReadOnly and Hidden attributes. A cancellation or failure removes this run's part files and the empty folders
/// it created; finished files stay.
/// </summary>
internal sealed class GuardedExtractor : IEntrySink
{
    private const int CopyBuffer = 1 << 18;
    /// <summary>How many file entries of one run may have the same name (each further one gets the next free name);
    /// more are refused, so that a small archive of one name repeated cannot fill a folder with numbered copies.</summary>
    public const int MaxCopiesOfOneName = 1000;
    private const long FreeSpaceInterval = 64L << 20;

    private readonly string _root;
    private readonly ArchiveExtractRequest _request;
    private readonly ImportLimits _limits;
    private readonly LimitGuard _guard;
    private readonly ProgressReporter _progress;
    private readonly string? _zone;
    private readonly Func<string, string, string?> _writeZone;
    private readonly CancellationToken _ct;

    // Where each entry goes: names compared case-insensitively on every system (foreign archives come from anywhere).
    private readonly TargetNames _plan;
    private readonly IReadOnlySet<int> _skippedAtStart;
    private readonly List<string> _createdDirs = [];
    // Keyed as the file system compares names: a folder entry spelled in another case is the folder made for it.
    private readonly HashSet<string> _createdDirSet = new(TargetNames.DefaultComparer);
    private readonly List<(ForeignEntry Entry, string Path)> _dirEntries = [];
    private readonly Dictionary<string, (string Path, string? Identity)> _filesByArchivePath = new(StringComparer.Ordinal);
    /// <summary>The first copy written for each file entry that hard links name (<see cref="ForeignEntry.LinkTargetIndex"/>):
    /// later links to the same file copy it instead of reading the archive again.</summary>
    private readonly Dictionary<int, (string Path, string? Identity)> _linkCopies = [];
    private readonly Dictionary<string, int> _copies = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _errors = [], _warnings = [];
    private readonly List<ExtractedFile> _out = [];
    private string? _currentPart, _lastIdentity;
    private long _sinceFreeCheck;
    private int _ok, _failed, _existing, _unsafe, _links, _unsupported, _renamed, _unverified, _foldersFailed;

    /// <summary>True when this run wrote a file under the archive path <paramref name="key"/> (normalized).</summary>
    internal bool Wrote(string key) => _filesByArchivePath.ContainsKey(key);

    /// <param name="reservedTargets">Relative paths (as the archive names them, after the prefix) of every selected
    /// file and folder, when the listing is complete: their own names, which a free name never takes.</param>
    /// <param name="skippedAtStart">Entries (by index) that <see cref="SkippedAtStart"/> found already there in Skip
    /// mode before the start: left alone, whatever is at their name by now, as the checks before the start left them out.</param>
    public GuardedExtractor(string destination, ArchiveExtractRequest request, ImportLimits limits, LimitGuard guard,
        ProgressReporter progress, string archivePath, ZoneMark zone, IEnumerable<string>? reservedTargets, IReadOnlySet<int>? skippedAtStart,
        CancellationToken ct)
    {
        _root = Root(destination);
        _skippedAtStart = skippedAtStart ?? new HashSet<int>();
        _request = request;
        _limits = limits;
        _guard = guard;
        _progress = progress;
        _ct = ct;
        // The zone read when the archive was opened; one that could not be read is the Internet zone, with a warning.
        _zone = ZoneOverride ?? zone.Text;
        if (ZoneOverride is null && zone.Warning is { } zoneWarning) _warnings.Add(zoneWarning);
        _writeZone = ZoneWriterOverride ?? Extractor.WriteZoneIdentifier;
        _plan = NewPlan(_root, request, archivePath, reservedTargets);
        try { CreateRoot(); }
        catch
        {
            Abort(); // the levels made before one failed
            throw;
        }
    }

    /// <summary>The destination's full path, ending in a separator.</summary>
    private static string Root(string destination) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)) + Path.DirectorySeparatorChar;

    /// <summary>The plan of one extraction's targets: names compared case-insensitively, every selected entry's own name
    /// reserved. The archive being read is taken like a file of an earlier pass: an entry of its name gets a free name in
    /// every mode, so extracting next to the archive never replaces it; by its file identity also when the destination
    /// reaches it by another path (a link to its folder, a junction, a mapped drive).</summary>
    private static TargetNames NewPlan(string root, ArchiveExtractRequest request, string archivePath, IEnumerable<string>? reservedTargets)
    {
        var own = new List<string>();
        foreach (var rel in reservedTargets ?? [])
            if (EntryNames.Normalize(rel, int.MaxValue, out var n) is null && n is not null)
            {
                EntryNames.MapForWindows(n, out var mapped);
                if (PathSafety.Validate(mapped) is null) own.Add(PathSafety.Resolve(root, mapped));
            }
        return new TargetNames(root, StringComparer.OrdinalIgnoreCase, own, [.. request.WrittenEarlier ?? [], Path.GetFullPath(archivePath)],
            TargetNames.FileIdentity(archivePath));
    }

    /// <summary>The entry's path below the destination as the extraction writes it (normalised, with the characters
    /// Windows does not allow mapped), or null when its name is refused.</summary>
    private static string? Mapped(string relativePath, ImportLimits limits)
    {
        if (EntryNames.Normalize(relativePath, limits.MaxPathDepth, out var normalized) is not null) return null;
        EntryNames.MapForWindows(normalized!, out var mapped);
        return PathSafety.Validate(mapped) is null ? mapped : null;
    }

    /// <summary>
    /// Before the start, in Skip mode: the file and hard-link entries (by index) an extraction leaves alone because their
    /// names are already in the destination (a link by its own name, whatever file it names), planned in archive order exactly as <see cref="Accept"/> plans them (the same names, the
    /// same case-insensitive comparison, the archive being read and files of an earlier pass taken). The extraction then
    /// skips exactly these, so the checks before the start may leave them out.
    /// </summary>
    internal static HashSet<int> SkippedAtStart(string destination, ArchiveExtractRequest request, ImportLimits limits, string archivePath,
        IEnumerable<string>? reservedTargets, IEnumerable<(ForeignEntry Entry, string Relative)> entries)
    {
        var skipped = new HashSet<int>();
        if (request.Overwrite != OverwriteMode.Skip) return skipped;
        string root = Root(destination);
        var plan = NewPlan(root, request, archivePath, reservedTargets);
        foreach (var (e, rel) in entries)
        {
            if (e.Type is not (EntryType.File or EntryType.Directory or EntryType.HardLink) || e.Unsafe is not null || e.Unsupported is not null) continue;
            if (e.Type == EntryType.Directory && EntryNames.IsRoot(rel)) continue;
            if (Mapped(rel, limits) is not { } mapped) continue;
            string full = PathSafety.Resolve(root, mapped);
            var target = plan.Plan(full, e.Type == EntryType.Directory, request.Overwrite, TargetNames.SpelledOtherwise(root, mapped, full));
            if (target.Outcome == TargetNames.Outcome.Skipped && (e.HasData || e.Type == EntryType.HardLink)) skipped.Add(e.Index);
        }
        return skipped;
    }

    private static readonly AsyncLocal<string?> ZoneSeam = new();
    private static readonly AsyncLocal<Func<string, string, string?>?> ZoneWriterSeam = new();
    private static readonly AsyncLocal<long?> FreeSpaceIntervalSeam = new();
    private static readonly AsyncLocal<int?> MaxCopiesSeam = new();
    private static readonly AsyncLocal<Func<string, string>?> PartNameSeam = new();

    /// <summary>For tests (this async flow only): the Mark-of-the-Web to give files instead of the archive's own.</summary>
    internal static string? ZoneOverride { get => ZoneSeam.Value; set => ZoneSeam.Value = value; }
    /// <summary>For tests: writes the Mark-of-the-Web instead of <see cref="Extractor.WriteZoneIdentifier"/>.</summary>
    internal static Func<string, string, string?>? ZoneWriterOverride { get => ZoneWriterSeam.Value; set => ZoneWriterSeam.Value = value; }
    /// <summary>For tests: how many bytes are written between free-space checks (64 MiB).</summary>
    internal static long? FreeSpaceIntervalOverride { get => FreeSpaceIntervalSeam.Value; set => FreeSpaceIntervalSeam.Value = value; }
    /// <summary>For tests: how many file entries may have one name (<see cref="MaxCopiesOfOneName"/>).</summary>
    internal static int? MaxCopiesOverride { get => MaxCopiesSeam.Value; set => MaxCopiesSeam.Value = value; }
    /// <summary>How many file entries of one run may have the same name.</summary>
    internal static int MaxCopies => MaxCopiesOverride ?? MaxCopiesOfOneName;
    /// <summary>For tests: the part file name for a target, instead of <see cref="Extractor.PartName"/>.</summary>
    internal static Func<string, string>? PartNameOverride { get => PartNameSeam.Value; set => PartNameSeam.Value = value; }

    private static string Esc(string s) => DisplayText.Escape(s);
    private static string Msg(string s) => DisplayText.Message(s);
    private string Full(string relative) => PathSafety.Resolve(_root, relative);
    private string Relative(string full) => Path.GetRelativePath(_root, full).Replace('\\', '/');

    private void CreateRoot()
    {
        string root = _root.TrimEnd(Path.DirectorySeparatorChar);
        if (Directory.Exists(root)) return;
        // Create the missing part of the destination one level at a time, so a cancel can remove what this run made.
        var missing = new Stack<string>();
        for (string? d = root; d is not null && !Directory.Exists(d); d = Path.GetDirectoryName(d)) missing.Push(d);
        while (missing.TryPop(out var d)) CreateDir(d);
    }

    /// <summary>Makes one folder whose parent exists; recorded as this run's only when this run made it (a folder
    /// another program made meanwhile is never removed).</summary>
    private void CreateDir(string full)
    {
        if (Extractor.MakeFolder(full) && _createdDirSet.Add(full)) _createdDirs.Add(full);
    }

    /// <summary>Creates the missing folders from the destination down to <paramref name="dir"/>, one level at a time,
    /// recording each as made by this run.</summary>
    private void EnsureFolder(string dir)
    {
        var missing = new Stack<string>();
        string root = _root.TrimEnd(Path.DirectorySeparatorChar);
        for (string? d = dir; d is not null && d.Length > root.Length && !Directory.Exists(d); d = Path.GetDirectoryName(d)) missing.Push(d);
        while (missing.TryPop(out var d)) CreateDir(d);
    }

    public void Fail(ForeignEntry entry, string message)
    {
        if (!entry.HasData) return;
        _failed++;
        _errors.Add($"{Esc(entry.Path)}: {message}");
    }

    public void Damaged(string message)
    {
        _failed++;
        _errors.Add(message);
    }

    public void Warn(string message) => _warnings.Add(message);

    private void Refuse(ref int counter, ForeignEntry e, string why)
    {
        counter++;
        _errors.Add($"{Esc(e.Path)}: not extracted: {Msg(why)}");
    }

    public void Accept(ForeignEntry e, string relativePath, Func<EntryContent>? open)
    {
        _guard.Checkpoint();
        if (e.Type == EntryType.Anti)
        {
            _warnings.Add(e.AntiWarning());
            return;
        }
        if (e.Unsafe is { } overlap) { Refuse(ref _unsafe, e, overlap); return; }
        if (_skippedAtStart.Contains(e.Index))
        {
            _existing++;
            return;
        }
        // A folder named ".", "./" or "/" is the destination itself, which exists already.
        if (e.Type == EntryType.Directory && EntryNames.IsRoot(relativePath)) return;
        if (EntryNames.Normalize(relativePath, _limits.MaxPathDepth, out var normalized) is { } why) { Refuse(ref _unsafe, e, why); return; }
        bool renamed = EntryNames.MapForWindows(normalized!, out var mapped);
        if (PathSafety.Validate(mapped) is { } invalid) { Refuse(ref _unsafe, e, invalid); return; }
        switch (e.Type)
        {
            case EntryType.SymbolicLink:
                Refuse(ref _links, e, e.LinkTarget is { } t ? $"a symbolic link (to '{t}'); links are never created" : "a symbolic link; links are never created");
                return;
            case EntryType.Special:
                Refuse(ref _unsupported, e, e.Unsupported ?? "not a regular file");
                return;
        }
        if (e.Unsupported is { } unsupported) { Refuse(ref _unsupported, e, unsupported); return; }
        (string Path, string? Identity) hardLinkSource = default;
        if (e.Type == EntryType.HardLink)
        {
            string? key = e.LinkTarget is { } lt && EntryNames.Normalize(lt, int.MaxValue, out var ln) is null ? ln : null;
            bool found = e.LinkTargetIndex is { } ti
                ? _linkCopies.TryGetValue(ti, out hardLinkSource)
                : key is not null && _filesByArchivePath.TryGetValue(key, out hardLinkSource);
            // A file this run did not write (not selected, or skipped) is copied from the archive when the format can.
            if (!found && open is null)
            {
                Refuse(ref _links, e, $"a hard link to '{e.LinkTarget}', which is not a file this extraction wrote; links are never created");
                return;
            }
        }

        try
        {
            string full = Full(mapped);
            if (e.Type != EntryType.Directory)
            {
                int copies = _copies[full] = _copies.GetValueOrDefault(full) + 1, max = MaxCopies;
                if (copies > max)
                {
                    Refuse(ref _unsafe, e, $"more than {max.ToString("N0", CultureInfo.InvariantCulture)} entries of this archive have this name");
                    return;
                }
            }
            var plan = _plan.Plan(full, e.Type == EntryType.Directory, _request.Overwrite, TargetNames.SpelledOtherwise(_root, mapped, full));
            switch (plan.Outcome)
            {
                case TargetNames.Outcome.Unsafe:
                    Refuse(ref _unsafe, e, plan.Reason ?? TargetNames.LinkRefused);
                    return;
                case TargetNames.Outcome.Skipped:
                    _existing++;
                    return;
                case TargetNames.Outcome.Failed:
                    _failed++;
                    _errors.Add($"{Esc(e.Path)}: {Msg(plan.Reason ?? "it could not be written")}");
                    return;
            }
            string target = plan.Path!;
            bool replace = plan.Replaces;
            renamed |= plan.Renamed;
            if (e.Type == EntryType.Directory)
            {
                EnsureFolder(target);
                if (renamed) _warnings.Add($"'{Esc(e.Path)}' was saved as '{Esc(Relative(target))}'");
                if (_createdDirSet.Contains(target)) _dirEntries.Add((e, target));
                return;
            }
            EnsureFolder(Path.GetDirectoryName(target)!);
            if (hardLinkSource.Path is not null)
            {
                if (OpenWrittenFile(hardLinkSource) is not { } source)
                {
                    Refuse(ref _links, e, $"a hard link to '{e.LinkTarget}', which is no longer the file this extraction wrote; links are never followed");
                    return;
                }
                using var copy = new CountingStream(source, _guard);
                Write(e, target, replace, renamed, new EntryContent(copy, Verified: false));
            }
            else if (e.Type == EntryType.HardLink)
            {
                EntryContent content;
                try { content = open!(); }
                catch (Exception ex) when (ForeignErrors.IsDecoderFailure(ex))
                {
                    _failed++;
                    _errors.Add($"{Esc(e.Path)}: damaged data ({Esc(ForeignErrors.Reason(ex))})");
                    return;
                }
                try
                {
                    using (content.Stream) Write(e, target, replace, renamed, content);
                }
                catch (EntryDataException) { } // counted and reported; the archive's own pass goes on
                if (e.LinkTargetIndex is { } ti && _out.Count > 0 && _out[^1].Index == e.Index)
                    _linkCopies.TryAdd(ti, (_out[^1].Path, _lastIdentity));
            }
            else
            {
                EntryContent content;
                try { content = open!(); }
                catch (NotSupportedException ex)
                {
                    _unsupported++;
                    _errors.Add(ex.Message.StartsWith(Esc(e.Path), StringComparison.Ordinal) ? ex.Message : $"{Esc(e.Path)}: {Msg(ex.Message)}");
                    return;
                }
                catch (Exception ex) when (ForeignErrors.IsDecoderFailure(ex))
                {
                    // Damaged before the first byte (a wrong verifier, a damaged header of the data): the same as later.
                    _failed++;
                    _errors.Add($"{Esc(e.Path)}: {(e.Encrypted ? "wrong password or damaged file" : "damaged data")} ({Msg(ForeignErrors.Reason(ex))})");
                    throw new EntryDataException(ex);
                }
                Write(e, target, replace, renamed, content);
            }
            // A later hard link may name this file by its archive path.
            if (_out.Count > 0 && _out[^1].Index == e.Index && EntryNames.Normalize(e.Path, int.MaxValue, out var own) is null)
                _filesByArchivePath[own!] = (_out[^1].Path, _lastIdentity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not (ExpansionLimitException or FreeSpaceException or EntryLimitException))
        {
            // A folder that could not be made, a file that could not be opened… (data errors are handled in Write).
            if (e.HasData) _failed++;
            else if (e.Type == EntryType.Directory) _foldersFailed++;
            _errors.Add($"{Esc(e.Path)}: {Msg(ex.Message)}");
        }
    }

    private void Write(ForeignEntry e, string target, bool replace, bool renamed, EntryContent content)
    {
        // Checked again here, without the plan's answers: a folder on the way may have become a link since.
        if (TargetNames.LinkOnTheWay(_root, target) is { } link)
        {
            Refuse(ref _unsafe, e, link);
            return;
        }
        if (TooLongName(_root, target) is { } tooLong)
        {
            _failed++;
            _errors.Add($"{Esc(e.Path)}: not extracted: the name '{Esc(tooLong)}' is longer than {EntryNames.MaxComponent} characters, which file systems refuse");
            return;
        }
        string part = PartNameOverride?.Invoke(target) ?? Extractor.PartName(target);
        _progress.Current(e.Path);
        _lastIdentity = null;
        bool keep = false;
        try
        {
            using (var fs = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                _currentPart = part; // only now: a file that was there under this name is never deleted
                _lastIdentity = TargetNames.FileIdentity(fs.SafeFileHandle);
                var buf = new byte[CopyBuffer];
                while (true)
                {
                    _guard.Gate?.WaitIfPaused(_ct);
                    int n = ReadContent(content.Stream, buf);
                    if (n == 0) break;
                    fs.Write(buf, 0, n);
                    _progress.Output(n);
                    _sinceFreeCheck += n;
                    if (_sinceFreeCheck >= (FreeSpaceIntervalOverride ?? FreeSpaceInterval))
                    {
                        _sinceFreeCheck = 0;
                        FreeSpace.CheckWhileWriting(_root, _limits);
                    }
                }
            }
            // Verified (the stream throws at its end otherwise). The mark goes on the part file first, so the file
            // never exists without it and a ReadOnly attribute cannot keep it out.
            if (_zone is not null && _writeZone(part, _zone) is { } why) _warnings.Add(Extractor.ZoneWarning(Esc(e.Path), why));
            if (replace && _request.BeforeReplace is { } before)
            {
                try { before(target); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _failed++;
                    _errors.Add($"{Esc(e.Path)}: the existing file was not replaced ({Msg(ex.Message)})");
                    return;
                }
            }
            if (TargetNames.LinkOnTheWay(_root, target) is { } moved)
            {
                Refuse(ref _unsafe, e, moved);
                return;
            }
            if (replace)
            {
                if (new FileInfo(target).LinkTarget is not null) _warnings.Add(Extractor.LinkReplaced(Esc(e.Path)));
                FileRetry.AllowReplace(target);
            }
            FileRetry.Move(part, target, overwrite: replace, _ct);
            _currentPart = null;
            SetFileMetadata(target, e);
            _ok++;
            if (!content.Verified) _unverified++;
            if (renamed)
            {
                _renamed++;
                _warnings.Add($"'{Esc(e.Path)}' was saved as '{Esc(Relative(target))}'");
            }
            _out.Add(new ExtractedFile(e.Index, target));
            _progress.FileDone();
        }
        catch (EntryDataException ex)
        {
            _failed++;
            _errors.Add($"{Esc(e.Path)}: {(e.Encrypted ? "wrong password or damaged file" : "damaged data")} ({Msg(ForeignErrors.Reason(ex.InnerException!))})");
            keep = _request.KeepBroken;
            // A broken file that is kept holds bytes the archive chose, as a finished one does: it gets the mark too.
            if (keep && _zone is not null && _writeZone(part, _zone) is { } why) _warnings.Add(Extractor.ZoneWarning(Esc(e.Path), why));
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not (ExpansionLimitException or FreeSpaceException or EntryLimitException))
        {
            _failed++;
            _errors.Add($"{Esc(e.Path)}: {Msg(ex.Message)}");
        }
        finally
        {
            if (_currentPart is not null)
            {
                if (!keep) TryDelete(_currentPart);
                _currentPart = null;
            }
        }
    }

    /// <summary>The first name below <paramref name="root"/> on the way to <paramref name="target"/> that is longer
    /// than 255 UTF-16 units (no file system takes it), or null.</summary>
    internal static string? TooLongName(string root, string target) =>
        Path.GetRelativePath(root, target).Split(Path.DirectorySeparatorChar).FirstOrDefault(n => n.Length > EntryNames.MaxComponent);

    /// <summary>The file this run wrote for a hard link's target, opened for reading if it is still that file: no link
    /// at its name or on the way to it, and the same file identity as when it was written. Null when it is not.</summary>
    private FileStream? OpenWrittenFile((string Path, string? Identity) written)
    {
        if (TargetNames.LinkOnTheWay(_root, written.Path) is not null || new FileInfo(written.Path).LinkTarget is not null) return null;
        var fs = new FileStream(written.Path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBuffer);
        if (written.Identity is null || TargetNames.FileIdentity(fs.SafeFileHandle) == written.Identity) return fs;
        fs.Dispose();
        return null;
    }

    private static int ReadContent(Stream s, byte[] buf)
    {
        try { return s.Read(buf, 0, buf.Length); }
        catch (Exception ex) when (ForeignErrors.IsDecoderFailure(ex)) { throw new EntryDataException(ex); }
    }

    private void SetFileMetadata(string path, ForeignEntry e)
    {
        try
        {
            if (_request.RestoreTimes && e.ModifiedUtc is { } m) File.SetLastWriteTimeUtc(path, Clamp(m));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        try
        {
            if (_request.RestoreAttributes && OperatingSystem.IsWindows() && (e.ReadOnly || e.Hidden))
            {
                var a = File.GetAttributes(path);
                if (e.ReadOnly) a |= FileAttributes.ReadOnly;
                if (e.Hidden) a |= FileAttributes.Hidden;
                File.SetAttributes(path, a);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static DateTime Clamp(DateTime utc)
    {
        var min = new DateTime(1601, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var max = new DateTime(9999, 12, 30, 0, 0, 0, DateTimeKind.Utc);
        return utc < min ? min : utc > max ? max : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
    }

    public ArchiveExtractResult Result()
    {
        // Folders' times and attributes at the end (writing files changes a folder's time), deepest first, and only
        // on folders this run created.
        foreach (var (e, path) in _dirEntries.OrderByDescending(d => d.Path.Length))
        {
            // Each on its own: a time the file system refuses does not keep Hidden from being set.
            try
            {
                if (_request.RestoreTimes && e.ModifiedUtc is { } m) Directory.SetLastWriteTimeUtc(path, Clamp(m));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            try
            {
                if (_request.RestoreAttributes && OperatingSystem.IsWindows() && e.Hidden)
                    File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return new ArchiveExtractResult
        {
            FilesOk = _ok,
            FilesFailed = _failed,
            SkippedExisting = _existing,
            SkippedUnsafe = _unsafe,
            SkippedLinks = _links,
            SkippedUnsupported = _unsupported,
            Renamed = _renamed,
            Unverified = _unverified,
            FoldersFailed = _foldersFailed,
            Errors = [.. _errors],
            Warnings = [.. _warnings],
            Written = [.. _out],
        };
    }

    /// <summary>After a cancellation or a failure: this run's part file goes, then the folders this run created that
    /// are still empty, deepest first. Finished files stay; nothing else is touched.</summary>
    public void Abort()
    {
        if (_currentPart is not null) TryDelete(_currentPart);
        _currentPart = null;
        for (int i = _createdDirs.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Directory.Exists(_createdDirs[i]) && !Directory.EnumerateFileSystemEntries(_createdDirs[i]).Any())
                    Directory.Delete(_createdDirs[i]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
