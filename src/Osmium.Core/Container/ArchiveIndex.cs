using System.Buffers.Binary;
using System.Text;
using Osmium.Core.Archives;
using Osmium.Core.IO;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Container;

public enum EntryKind : byte { File = 0, Directory = 1 }

public readonly record struct Segment(int Frame, long Offset, long Length);

public sealed class ArchiveEntry
{
    public required string Path { get; init; }
    public EntryKind Kind { get; init; }
    public DateTime? ModifiedUtc { get; init; }
    public DateTime? CreatedUtc { get; init; }
    public FileAttributes? Attributes { get; init; }
    public long Size { get; init; }
    public IReadOnlyList<Segment> Segments { get; init; } = [];
    public UInt128 Hash { get; init; }

    public string Name => Path.Contains('/') ? Path[(Path.LastIndexOf('/') + 1)..] : Path;
    public bool IsDirectory => Kind == EntryKind.Directory;
}

public sealed record BlockInfo(int Frame, long Offset, long FrameLength, long RawSize, long DecodeMemory, BlockDescriptor Descriptor)
{
    public long PackedSize => FrameLength - Osa.FrameHeaderSize;
}

/// <summary>What a reader accepts in a file list, checked as it is decoded (FORMAT §3).</summary>
public sealed record IndexLimits
{
    /// <summary>The most entries; the format allows 2^26.</summary>
    public long MaxEntries { get; init; } = 1 << 26;
    /// <summary>The most '/'-separated components in a path; the format sets none.</summary>
    public int MaxPathDepth { get; init; } = int.MaxValue;
    public static IndexLimits Default { get; } = new();
}

/// <summary>Archive index (FORMAT §3).</summary>
public sealed class ArchiveIndex
{
    public const int Version = 1;
    /// <summary>Metadata key of container 1.1: the offset of the spare copy of the index frame (<see cref="SpareCopies"/>).</summary>
    public const string SparesKey = "spares";
    /// <summary>Metadata key: what made the archive (<see cref="OsaWriterOptions.Creator"/>), written by the writer in
    /// every archive since 0.2.0; encrypted archives keep it only here (FORMAT §5).</summary>
    public const string CreatorKey = "creator";
    public const FileAttributes StoredAttributes = (FileAttributes)0x2027;

    public List<BlockInfo> Blocks { get; } = [];
    public List<ArchiveEntry> Entries { get; } = [];
    public Dictionary<string, byte[]> Metadata { get; } = new(StringComparer.Ordinal);

    public string? MetaString(string key) => Metadata.TryGetValue(key, out var v) ? Encoding.UTF8.GetString(v) : null;

    /// <summary>
    /// The order of the file list (FORMAT §3): that of the paths' UTF-8 bytes, without encoding them. UTF-8 keeps the
    /// order of the characters' code points, so they are compared one character at a time; a lone surrogate counts as
    /// U+FFFD, which the UTF-8 encoder writes in its place.
    /// </summary>
    public static int ComparePaths(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j] && !char.IsSurrogate(a[i])) { i++; j++; continue; }
            Rune.DecodeFromUtf16(a.AsSpan(i), out var ra, out int na);
            Rune.DecodeFromUtf16(b.AsSpan(j), out var rb, out int nb);
            if (ra != rb) return ra.Value.CompareTo(rb.Value);
            i += na;
            j += nb;
        }
        return i < a.Length ? 1 : j < b.Length ? -1 : 0; // a prefix comes first
    }

    public byte[] Serialize()
    {
        var w = new BlobWriter().U(Version).U((ulong)Blocks.Count);
        foreach (var b in Blocks)
        {
            // Every record is length-prefixed: newer writers may append fields that older readers skip.
            var rec = new BlobWriter().U(0).U((ulong)b.FrameLength).U((ulong)b.RawSize)
                .U((ulong)((b.DecodeMemory + 1023) / 1024)).Bytes(b.Descriptor.Serialize());
            w.Bytes(rec.ToArray());
        }

        var sorted = Entries.OrderBy(e => e.Path, Comparer<string>.Create(ComparePaths)).ToList();
        w.U((ulong)sorted.Count);
        byte[] prev = [];
        string? prevPath = null;
        Span<byte> h = stackalloc byte[16];
        foreach (var e in sorted)
        {
            var w0 = w;
            w = new BlobWriter();
            var p = Encoding.UTF8.GetBytes(e.Path);
            // Two names that are written as the same bytes (half of a surrogate pair becomes U+FFFD) would make an archive
            // no reader opens: refused here, before it is written.
            if (prevPath is not null && p.AsSpan().SequenceEqual(prev))
                throw new InvalidOperationException($"'{Text.DisplayText.Escape(prevPath)}' and '{Text.DisplayText.Escape(e.Path)}' would be stored as the same name.");
            prevPath = e.Path;
            int shared = 0;
            while (shared < p.Length && shared < prev.Length && p[shared] == prev[shared]) shared++;
            w.U((ulong)shared).U((ulong)(p.Length - shared)).Raw(p.AsSpan(shared));
            prev = p;
            w.B((byte)e.Kind);
            ulong present = (e.ModifiedUtc.HasValue ? 1u : 0u) | (e.CreatedUtc.HasValue ? 2u : 0u) | (e.Attributes.HasValue ? 4u : 0u);
            w.U(present);
            if (e.ModifiedUtc is { } m) w.U64((ulong)StorableTime(m, out _).ToFileTimeUtc());
            if (e.CreatedUtc is { } c) w.U64((ulong)StorableTime(c, out _).ToFileTimeUtc());
            if (e.Attributes is { } a) w.U((ulong)(a & StoredAttributes));
            if (e.Kind == EntryKind.File)
            {
                w.U((ulong)e.Size).U((ulong)e.Segments.Count);
                foreach (var s in e.Segments) w.U((ulong)s.Frame).U((ulong)s.Offset).U((ulong)s.Length);
                BinaryPrimitives.WriteUInt128LittleEndian(h, e.Hash);
                w.Raw(h);
            }
            w0.Bytes(w.ToArray());
            w = w0;
        }
        w.U((ulong)Metadata.Count);
        foreach (var kv in Metadata.OrderBy(k => k.Key, StringComparer.Ordinal)) w.Str(kv.Key).Bytes(kv.Value);
        return w.ToArray();
    }

    /// <summary>The fewest bytes a block record can take: its length and five fields of at least one byte each.</summary>
    private const int MinBlockRecord = 6;
    /// <summary>The fewest bytes an entry record can take: its length, the two path lengths, the kind and the field mask.</summary>
    private const int MinEntryRecord = 5;
    /// <summary>The fewest bytes a segment can take: frame, offset and length.</summary>
    private const int MinSegment = 3;
    /// <summary>The fewest bytes a metadata item can take: the lengths of its key and its value.</summary>
    private const int MinMetadataItem = 2;

    /// <summary>
    /// The most path text a file list of <paramref name="length"/> bytes may decode to. A path may repeat up to 32 KiB of
    /// the one before it in a few bytes, so without this a small file list could decode to more text than memory holds;
    /// 64 bytes of text per byte of file list is far more than real archives need, and it is never less than 64 MiB
    /// nor more than 1 GiB.
    /// </summary>
    internal static long MaxPathText(int length) => Math.Clamp(64L * length, 64L << 20, 1L << 30);

    /// <summary>
    /// Decodes a file list. Every count is checked against the bytes that are left before anything is allocated for
    /// it, and against <paramref name="limits"/> before the first item is read; every path against the limits before it
    /// is added. Over a limit: <see cref="EntryLimitException"/>; a count or length the bytes cannot hold:
    /// <see cref="CorruptDataException"/>.
    /// </summary>
    public static ArchiveIndex Deserialize(ReadOnlySpan<byte> data, long headerLength, MethodRegistry registry, IndexLimits? limits = null)
    {
        limits ??= IndexLimits.Default;
        var r = new BlobReader(data);
        int ver = r.Int(1000);
        if (ver > Version) throw new NewerVersionException($"index version {ver}");
        if (ver != Version) throw new CorruptDataException($"Unsupported index version {ver}.");
        var idx = new ArchiveIndex();
        int nb = r.Int(1 << 24);
        if ((long)nb * MinBlockRecord > r.Remaining) throw new CorruptDataException("The file list declares more blocks than it holds.");
        long offset = headerLength;
        for (int i = 0; i < nb; i++)
        {
            var rr = new BlobReader(r.Bytes(1 << 20));
            // Sizes are validated as non-negative where they are read: a wrapped (negative) value would defeat every later check.
            const long Sane = long.MaxValue >> 12;
            long gap = rr.Long(Sane);
            long frameLen = rr.Long(Sane);
            ulong rawU = rr.U();
            long memKiB = rr.Long(Sane);
            if (rawU > (ulong)BlockLimits.MaxRawSize) throw new CorruptDataException("Block larger than the 1 GiB limit.");
            long raw = (long)rawU;
            // A block that needs a newer Osmium gets a stand-in, so the archive still opens and its other blocks extract.
            var desc = BlockDescriptor.DeserializeOrStandIn(rr.Bytes(1 << 16), registry, $"block {i}");
            // Each value is below 2^51, but millions of them could add up past 2^63 and wrap around: every block must end
            // where a file can (below 2^51 bytes), so that no offset plus length overflows later.
            if (gap > Sane - offset || frameLen > Sane - offset - gap)
                throw new CorruptDataException("The file list places a block past the end of any file.");
            offset += gap;
            idx.Blocks.Add(new BlockInfo(i, offset, frameLen, raw, memKiB * 1024, desc));
            offset += frameLen;
        }
        int ne = r.Int(1 << 26);
        if (ne > limits.MaxEntries) throw new EntryLimitException($"This archive holds {ne:N0} entries, more than the {limits.MaxEntries:N0} Osmium accepts.");
        if ((long)ne * MinEntryRecord > r.Remaining) throw new CorruptDataException("The file list declares more entries than it holds.");
        long pathText = 0, maxPathText = MaxPathText(data.Length);
        byte[] prev = [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < ne; i++)
        {
            var r2 = new BlobReader(r.Bytes(1 << 26));
            int shared = r2.Int(32768);
            int suffix = r2.Int(32768);
            if (shared > prev.Length || shared + suffix > 32768) throw new CorruptDataException("Corrupt path encoding in index.");
            pathText += shared + suffix;
            if (pathText > maxPathText) throw new CorruptDataException("The file list holds more path text than Osmium accepts.");
            var p = new byte[shared + suffix];
            prev.AsSpan(0, shared).CopyTo(p);
            r2.Raw(suffix).CopyTo(p.AsSpan(shared));
            // Every writer sorts the paths by their bytes (FORMAT §3): a path that does not come after the one before it
            // is damage or a crafted file list, never one Osmium wrote.
            if (i > 0 && p.AsSpan().SequenceCompareTo(prev) <= 0) throw new CorruptDataException("The paths in the file list are not in order.");
            prev = p;
            // '/' is one byte in UTF-8 and never part of another character, so the bytes give the depth.
            if (limits.MaxPathDepth < int.MaxValue && p.AsSpan().Count((byte)'/') + 1 is var depth && depth > limits.MaxPathDepth)
                throw new EntryLimitException($"A path in this archive is {depth} folders deep, more than the {limits.MaxPathDepth} Osmium accepts.");
            var kind = (EntryKind)r2.B();
            if (kind is not (EntryKind.File or EntryKind.Directory)) throw new CorruptDataException("Unknown entry kind.");
            ulong present = r2.U();
            DateTime? m = (present & 1) != 0 ? SafeFileTime((long)r2.U64()) : null;
            DateTime? c = (present & 2) != 0 ? SafeFileTime((long)r2.U64()) : null;
            FileAttributes? a = (present & 4) != 0 ? (FileAttributes)(int)r2.U() & StoredAttributes : null;
            long size = 0;
            List<Segment> segs = [];
            UInt128 hash = 0;
            if (kind == EntryKind.File)
            {
                size = r2.Long();
                int ns = r2.Int(1 << 24);
                if ((long)ns * MinSegment > r2.Remaining) throw new CorruptDataException("A file in the file list declares more segments than it holds.");
                segs = new List<Segment>(ns);
                long sum = 0;
                for (int s = 0; s < ns; s++)
                {
                    if (nb == 0) throw new CorruptDataException("A file refers to a block, but the archive has none.");
                    int frame = r2.Int(nb - 1);
                    ulong uoff = r2.U(), ulen = r2.U();
                    long raw = idx.Blocks[frame].RawSize;
                    // Unsigned comparisons: a crafted offset or length must not wrap around to pass the check.
                    if (ulen == 0 || uoff > (ulong)raw || ulen > (ulong)raw - uoff) throw new CorruptDataException("Segment points outside its block.");
                    long off = (long)uoff, len = (long)ulen;
                    segs.Add(new Segment(frame, off, len));
                    sum += len;
                }
                if (sum != size) throw new CorruptDataException("Segment lengths do not add up to the file size.");
                hash = BinaryPrimitives.ReadUInt128LittleEndian(r2.Raw(16));
            }
            string path = Encoding.UTF8.GetString(p);
            if (!seen.Add(path)) throw new CorruptDataException($"Duplicate path '{path}' in index.");
            idx.Entries.Add(new ArchiveEntry
            {
                Path = path, Kind = kind, ModifiedUtc = m, CreatedUtc = c, Attributes = a,
                Size = size, Segments = segs, Hash = hash,
            });
        }
        int nm = r.Int(1 << 16);
        if ((long)nm * MinMetadataItem > r.Remaining) throw new CorruptDataException("The file list declares more metadata than it holds.");
        for (int i = 0; i < nm; i++) idx.Metadata[r.Str(1024)] = r.Bytes(1 << 28).ToArray();
        return idx;
    }

    /// <summary>The earliest time a FILETIME holds (1601-01-01 UTC); the latest is after <see cref="DateTime.MaxValue"/>.</summary>
    public static readonly DateTime EarliestTime = DateTime.FromFileTimeUtc(0);

    /// <summary>A time as the file list stores it: in UTC, and never before <see cref="EarliestTime"/>
    /// (<paramref name="clamped"/> says it was).</summary>
    public static DateTime StorableTime(DateTime time, out bool clamped)
    {
        // Local times convert on their own; a time near DateTime.MinValue may convert to before it, and stays at 1601.
        DateTime utc = time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc);
        clamped = utc < EarliestTime;
        return clamped ? EarliestTime : utc;
    }

    private static DateTime? SafeFileTime(long ft)
    {
        try { return DateTime.FromFileTimeUtc(ft); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
