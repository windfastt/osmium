using Osmium.Core.Container;
using Osmium.Core.Text;

namespace Osmium.Core.Archives.Foreign;

internal enum EntryType { File, Directory, SymbolicLink, HardLink, Special, Anti }

/// <summary>One entry of a foreign archive, with what the guarded writer needs beyond <see cref="ArchiveItem"/>.</summary>
internal sealed class ForeignEntry
{
    public required int Index { get; init; }
    /// <summary>As the archive stores it, '/'-separated, no trailing '/' for folders; unchecked.</summary>
    public required string Path { get; init; }
    public EntryType Type { get; init; }
    public long? Size { get; init; }
    public long? PackedSize { get; init; }
    public DateTime? ModifiedUtc { get; init; }
    public bool Encrypted { get; init; }
    public string? Method { get; init; }
    /// <summary>A link's target as stored (display; for TAR hard links, the archive path of the file it names).</summary>
    public string? LinkTarget { get; init; }
    /// <summary>For a TAR hard link served after the main pass: the index of the file entry it names, whose data comes
    /// with the link (see <see cref="WithLinkTarget"/>).</summary>
    public int? LinkTargetIndex { get; init; }
    public bool ReadOnly { get; init; }
    public bool Hidden { get; init; }
    /// <summary>Why this entry cannot be extracted (sparse, device, a method Osmium cannot read…): SkippedUnsupported.</summary>
    public string? Unsupported { get; set; }
    /// <summary>Why this entry is refused before its name is even looked at (ZIP entries that overlap): SkippedUnsafe.</summary>
    public string? Unsafe { get; set; }

    public bool HasData => Type == EntryType.File;

    /// <summary>A copy refused for this one operation (the listing keeps the original).</summary>
    public ForeignEntry Refused(string unsupported) => new()
    {
        Index = Index, Path = Path, Type = Type, Size = Size, PackedSize = PackedSize, ModifiedUtc = ModifiedUtc,
        Encrypted = Encrypted, Method = Method, LinkTarget = LinkTarget, LinkTargetIndex = LinkTargetIndex, ReadOnly = ReadOnly,
        Hidden = Hidden, Unsupported = unsupported, Unsafe = Unsafe,
    };

    /// <summary>A copy of a hard link that names the file entry at <paramref name="index"/>.</summary>
    public ForeignEntry WithLinkTarget(int index) => new()
    {
        Index = Index, Path = Path, Type = Type, Size = Size, PackedSize = PackedSize, ModifiedUtc = ModifiedUtc,
        Encrypted = Encrypted, Method = Method, LinkTarget = LinkTarget, LinkTargetIndex = index, ReadOnly = ReadOnly,
        Hidden = Hidden, Unsupported = Unsupported, Unsafe = Unsafe,
    };

    public ArchiveItem ToItem() => new(Index, Path, Type == EntryType.Directory, Type == EntryType.Directory ? null : Size,
        PackedSize, ModifiedUtc, Encrypted, Method)
    {
        IsLink = Type is EntryType.SymbolicLink or EntryType.HardLink,
        LinkTarget = LinkTarget,
        // A deletion marker of an update is listed, but never as a file.
        IsSpecial = Type is EntryType.Special or EntryType.Anti,
    };

    /// <summary>The warning Extract and Test give for a deletion marker.</summary>
    public string AntiWarning() => $"{DisplayText.Escape(Path)}: a deletion marker of an update, not a file; skipped";
}

/// <summary>A file's data as the format decodes it. Reading <see cref="Stream"/> to its end also checks it: a file
/// that does not verify throws there, so the writer never sees a clean end of a wrong file.</summary>
/// <param name="Verified">False when the format stores no checksum for it (TAR, zstd frames without a checksum…).</param>
internal sealed record EntryContent(Stream Stream, bool Verified);

/// <summary>Reading an entry's data failed (damage, wrong password): the entry is already counted and reported; the
/// format decides whether the archive can go on (ZIP: next entry; 7z: next folder; streams: stop).</summary>
internal sealed class EntryDataException(Exception inner) : Exception(inner.Message, inner);

/// <summary>What Extract (the guarded writer) or Test does with each selected entry, in archive order.</summary>
internal interface IEntrySink
{
    /// <param name="relativePath">The entry's path below the destination (after <c>StripPrefix</c>), unchecked.</param>
    /// <param name="open">Opens the entry's data; valid only during the call. Not called for entries that are
    /// refused or skipped, whose data the format then skips (and still counts). For a hard link it is null, unless the
    /// format can read the linked file's data again for a link whose file this extraction did not write.</param>
    void Accept(ForeignEntry entry, string relativePath, Func<EntryContent>? open);
    /// <summary>The entry could not be read at all (an earlier entry of a solid block was damaged…).</summary>
    void Fail(ForeignEntry entry, string message);
    /// <summary>The archive is damaged where no single entry can be named (a TAR header, the end of a compressed
    /// stream): reported, and counted as one failed file so the result never reads as complete.</summary>
    void Damaged(string message);
    /// <summary>A note for the result (Test: "these files have no stored checksum").</summary>
    void Warn(string message);
    ArchiveExtractResult Result();
}

/// <summary>Progress by the convention of <see cref="IArchiveSource"/> (rule 6): output bytes against the total when
/// every selected size is known, else archive bytes read with totals of 0.</summary>
/// <param name="totalKnown">Every selected file's size is known, so the totals are exact (0 of 0 for an empty
/// selection); otherwise progress counts archive bytes read. By default, known when either total is above 0.</param>
internal sealed class ProgressReporter(IProgress<ExtractProgress>? progress, long bytesTotal, int filesTotal, Func<long> archiveBytesRead,
    bool? totalKnown = null)
{
    private long _output, _lastTick;
    private int _files;
    private string? _current;
    private bool _checking;

    public bool KnownTotal => totalKnown ?? (bytesTotal > 0 || filesTotal > 0);

    public void Output(long bytes)
    {
        _output += bytes;
        Maybe();
    }

    public void Current(string? name)
    {
        _current = name;
        Maybe(force: true);
    }

    /// <summary>The password is being checked (true) or was (false): reported as such, not as an entry name.</summary>
    public void PasswordCheck(bool checking)
    {
        _checking = checking;
        _current = null;
        Maybe(force: true);
    }

    /// <summary>The password check: bytes decoded of the entry being checked, reported beside the unchanged totals.</summary>
    public void Checking(long done, long total)
    {
        if (progress is null) return;
        long now = Environment.TickCount64;
        if (now - _lastTick < 100) return;
        _lastTick = now;
        total = Math.Max(total, 0);
        progress.Report(Report(CheckingPassword: true) with { CheckDone = Math.Min(Math.Max(done, 0), total), CheckTotal = total });
    }

    public void FileDone()
    {
        _files++;
        Maybe();
    }

    public void Final()
    {
        if (progress is null) return;
        progress.Report(KnownTotal
            ? new ExtractProgress(bytesTotal, bytesTotal, filesTotal, filesTotal, null)
            : new ExtractProgress(archiveBytesRead(), 0, _files, 0, null));
    }

    private ExtractProgress Report(bool CheckingPassword) => KnownTotal
        ? new ExtractProgress(Math.Min(_output, bytesTotal), bytesTotal, Math.Min(_files, filesTotal), filesTotal, _current, CheckingPassword)
        : new ExtractProgress(archiveBytesRead(), 0, _files, 0, _current, CheckingPassword);

    private void Maybe(bool force = false)
    {
        if (progress is null) return;
        long now = Environment.TickCount64;
        if (!force && now - _lastTick < 100) return;
        _lastTick = now;
        progress.Report(Report(_checking));
    }
}
