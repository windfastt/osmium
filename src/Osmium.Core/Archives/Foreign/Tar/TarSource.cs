using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using Osmium.Core.Archives.Foreign.Compression;
using Osmium.Core.Text;

namespace Osmium.Core.Archives.Foreign.Tar;

/// <summary>
/// A TAR archive, plain or inside gzip, bzip2, xz or Zstandard. Every operation reads the stream once from the start
/// (listing too), with its decoded bytes counted against the limits. TAR stores no checksum of the content, so
/// every file counts as unverified; the compression's own checks (gzip and bzip2 CRCs, xz block checks, zstd frame
/// checksums) are still verified when the stream ends. With <see cref="ArchiveOpenOptions.ListEagerly"/> false,
/// Open does not list, and the first operation that reads the whole archive fills <see cref="IArchiveSource.Items"/>.
/// </summary>
internal sealed class TarSource : ForeignSource
{
    private readonly SafeFileHandle _handle;
    private readonly StreamCompression _compression;
    private StreamLayout? _layout;
    private int _links, _specials;
    private bool _trailing;
    // Where the data of each listed entry starts in the decoded stream (after its header, the metadata records before
    // it and any sparse map), and the length of the whole decoded stream: what a pass reads up to an entry's end, and
    // what a full pass reads, exactly. Set with a complete listing.
    private List<long>? _dataStarts;
    private long _decodedLength;

    private TarSource(string path, StreamCompression compression, ArchiveOpenOptions options) : base(path, options)
    {
        _handle = OpenArchive();
        _compression = compression;
    }

    public static TarSource Open(string path, StreamCompression compression, ArchiveOpenOptions options, CancellationToken ct)
    {
        var s = new TarSource(path, compression, options);
        try
        {
            s.Initialize(ct);
            return s;
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    public override ArchiveKind Kind => ArchiveKind.Tar;
    public override string FormatName => _compression == StreamCompression.None ? "TAR" : "TAR + " + StreamCodecs.Name(_compression);
    public override bool IsEncrypted => false;

    private string Name => System.IO.Path.GetFileName(Path);

    private void Initialize(CancellationToken ct)
    {
        if (_compression != StreamCompression.None)
        {
            using var slice = new FileSlice(_handle, 0, FileLength, 256);
            _layout = ForeignErrors.Guard(Name, () => StreamCodecs.Inspect(_compression, slice, Options.Limits, Name, ct));
        }
        if (!Options.ListEagerly)
        {
            SetEntries([], complete: false);
            return;
        }
        var guard = new LimitGuard(Options.Limits, FileLength, ct);
        long lastReport = 0;
        var entries = new List<ForeignEntry>();
        var starts = new List<long>();
        long nameChars = 0;
        long read = 0;
        long length = Pass(guard, n => read = n, (reader, header) =>
        {
            entries.Add(Make(header, entries.Count, ref nameChars));
            starts.Add(reader.Position);
            long now = Environment.TickCount64;
            if (Options.ListingProgress is { } p && now - lastReport >= 50)
            {
                lastReport = now;
                p.Report(read);
            }
            return true;
        }, onEnd: null);
        if (_trailing) OpenWarnings.Add("data after the end of the TAR archive was ignored");
        Options.ListingProgress?.Report(FileLength);
        Listed(entries, starts, length);
    }

    private void Listed(List<ForeignEntry> entries, List<long> starts, long length)
    {
        _dataStarts = starts;
        _decodedLength = length;
        SetEntries(entries, complete: true);
    }

    /// <summary>Reads the archive once: <paramref name="visit"/> for each header (false stops), then the end checks.
    /// Returns how many decoded bytes it read (-1 when stopped).</summary>
    private long Pass(LimitGuard guard, Action<long> onRead, Func<TarHeaderReader, TarHeader, bool> visit, Action<Exception>? onEnd)
    {
        var slice = new FileSlice(_handle, 0, FileLength);
        slice.OnRead = n => onRead(slice.BytesRead);
        using var decoded = new CountingStream(StreamCodecs.Open(_compression, slice, Options.Limits, Name, guard.Token), guard);
        var reader = new TarHeaderReader(decoded);
        int count = 0;
        while (true)
        {
            TarHeader? header = ForeignErrors.Guard(Name, reader.Next);
            if (header is null) break;
            LimitGuard.CheckEntryCount(++count, Options.Limits);
            if (!visit(reader, header)) return -1;
        }
        // The compression's own checks run when its end is read (gzip CRC and length, xz index, bzip2 stream CRC).
        try { reader.DrainToEnd(new byte[1 << 16]); }
        catch (Exception e) when (onEnd is not null && ForeignErrors.IsDecoderFailure(e)) { onEnd(e); }
        catch (Exception e) when (ForeignErrors.IsDecoderFailure(e)) { throw ForeignErrors.Damaged(Name, e); }
        _trailing |= reader.TrailingData;
        return reader.Position;
    }

    private ForeignEntry Make(TarHeader h, int index, ref long nameChars)
    {
        // A backslash separates folders here as it does when the entry is written.
        string name = h.Name.Replace('\\', '/');
        string? tooLong = null;
        if (name.Length > EntryNames.MaxTotal)
        {
            name = name[..EntryNames.MaxTotal];
            tooLong = "a path longer than 32,000 characters";
        }
        nameChars += name.Length + (h.LinkName?.Length ?? 0);
        if (nameChars * 2 > Options.Limits.MemoryBudgetBytes / 4)
            throw new EntryLimitException("The file list of this archive is larger than Osmium accepts.");
        var type = h.Kind switch
        {
            TarKind.Directory => EntryType.Directory,
            TarKind.SymbolicLink => EntryType.SymbolicLink,
            TarKind.HardLink => EntryType.HardLink,
            TarKind.Special => EntryType.Special,
            _ => EntryType.File,
        };
        if (type is EntryType.SymbolicLink or EntryType.HardLink) _links++;
        if (type == EntryType.Special) _specials++;
        return new ForeignEntry
        {
            Index = index,
            Path = type == EntryType.Directory ? name.TrimEnd('/') : name,
            Type = type,
            Size = type == EntryType.File ? h.Size : null,
            PackedSize = null,
            ModifiedUtc = h.ModifiedUtc,
            LinkTarget = h.LinkName,
            ReadOnly = type == EntryType.File && h.Mode != 0 && (h.Mode & 0x80) == 0,
            Unsupported = h.Unsupported,
            Unsafe = tooLong,
        };
    }

    protected override void Run(Operation op)
    {
        bool complete = ItemsComplete;
        var listed = complete ? null : new List<ForeignEntry>();
        var listedStarts = complete ? null : new List<long>();
        long length = -1;
        var writer = op.Sink as GuardedExtractor;
        // The same decisions as the check before the start; when the listing was not complete, nothing was counted
        // before the start, and what the extraction wrote is asked of it.
        var links = new TarLinks(op.Selected, op.SkippedAtStart.Concat(op.RefusedAtStart).ToHashSet(), writes: writer is not null,
            GuardedExtractor.MaxCopies, wrote: complete ? null : writer is null ? null : writer.Wrote);
        long nameChars = 0;
        int index = 0, unverified = 0;
        bool damaged = false;
        // Selected hard links whose file the main pass does not write: served after it, by one more pass.
        var pending = new List<(ForeignEntry Link, TarLinks.Decision Decision)>();
        try
        {
            length = Pass(op.Guard, read => op.Read(read - op.ArchiveBytesRead), (reader, header) =>
            {
                if (complete && index >= Entries.Count) throw new Osmium.Core.Pipeline.CorruptDataException("damaged data (the archive changed since it was opened)");
                var e = complete ? Entries[index] : Make(header, index, ref nameChars);
                index++;
                listed?.Add(e);
                listedStarts?.Add(reader.Position);
                var decision = links.Next(e);
                if (op.Selected(e) is not { } rel) return true;
                if (e.HasData) unverified++;
                Debug.Assert(!complete || writer is null || e.Type != EntryType.HardLink || e.LinkTarget is not { } lt
                    || EntryNames.Normalize(lt, int.MaxValue, out var key) is not null || !writer.Wrote(key!) || decision.Step is TarLinks.Step.Copy or TarLinks.Step.LeftAlone,
                    "a hard link to a file the extraction wrote is not planned as a copy of it");
                switch (decision.Step)
                {
                    // A hard link whose file the main pass does not write (not selected, refused, or left alone as
                    // already there) waits for the pass after this one, which reads the files such links name once,
                    // in archive order. Later links to the same file copy what the first one wrote.
                    case TarLinks.Step.SecondPass or TarLinks.Step.CopyOfSecondPass:
                        pending.Add((e.WithLinkTarget(decision.Target), decision));
                        return true;
                    case TarLinks.Step.Copy:
                        op.Sink.Accept(e, rel, null);
                        return true;
                }
                op.Sink.Accept(e, rel, e.HasData ? () => new EntryContent(reader.OpenData(), Verified: false) : null);
                return true;
            }, onEnd: ex =>
            {
                damaged = true;
                op.Sink.Damaged($"{DisplayText.Escape(Name)}: damaged data ({DisplayText.Message(ForeignErrors.Reason(ex))}); the files read before this point were not checked");
            });
        }
        catch (Exception ex) when (ex is EntryDataException || ForeignErrors.IsDecoderFailure(ex))
        {
            damaged = true;
            var reason = ex is EntryDataException ? ex.InnerException! : ex;
            if (complete)
            {
                // Every selected file after the damage could not be read.
                foreach (var e in Entries.Skip(index))
                    if (op.Selected(e) is not null) op.Sink.Fail(e, "not read: the archive is damaged before it");
            }
            if (ex is not EntryDataException)
                op.Sink.Damaged($"{DisplayText.Escape(Name)}: damaged data ({DisplayText.Message(ForeignErrors.Reason(reason))}); the rest of the archive could not be read");
        }
        // The files these links name come before them, so they are read even when the archive is damaged later on.
        if (pending.Count > 0) ServeLinks(op, links.Serve(pending), complete);
        if (listed is not null && !damaged) Listed(listed, listedStarts!, length);
        if (op.Sink is EntryTester && unverified > 0 && !damaged)
            op.Sink.Warn($"{Count(unverified)} file(s) have no stored checksum; the archive's structure was read completely"
                + (_compression == StreamCompression.None ? "." : $" and its {StreamCodecs.Name(_compression)} checks passed."));
    }

    /// <summary>
    /// Writes the hard links whose files the main pass did not write, from one more pass over the archive that reads
    /// the files they name in archive order (counted against the limits, and in the check before decoding by
    /// <see cref="DecodedBeyond"/>), in the order <see cref="TarLinks.Serve"/> gives. Links to the same file after the
    /// first copy that file; one whose first copy was not written is not extracted (when the listing was
    /// <paramref name="complete"/>, only the first link to a file may read the archive).
    /// </summary>
    private void ServeLinks(Operation op, List<(ForeignEntry Link, TarLinks.Decision Decision, bool Taken)> served, bool complete)
    {
        CountingStream? decoded = null;
        TarHeaderReader? reader = null;
        int at = -1;
        bool used = false;
        try
        {
            foreach (var (link, decision, _) in served)
            {
                bool read = decision.Step == TarLinks.Step.SecondPass || !complete;
                op.Sink.Accept(link, op.Selected(link)!, read ? () => new EntryContent(Data(link.LinkTargetIndex!.Value), Verified: false) : null);
            }
        }
        finally { decoded?.Dispose(); }

        Stream Data(int index)
        {
            // Only when an earlier copy of the same file failed: that file is read again on its own.
            if (index < at || index == at && used) return DataOf(index, op.Guard);
            if (reader is null)
            {
                decoded = new CountingStream(StreamCodecs.Open(_compression, new FileSlice(_handle, 0, FileLength), Options.Limits, Name, op.Token), op.Guard);
                reader = new TarHeaderReader(decoded);
            }
            for (; at < index; at++)
                if (reader.Next() is null) throw new Osmium.Core.Pipeline.CorruptDataException("damaged data (the archive changed since it was read)");
            used = true;
            return reader.OpenData();
        }
    }

    /// <summary>What an operation decodes beyond the selected files' sizes, from where each entry lies in the decoded
    /// stream (so headers, metadata records, sparse maps, padding and the data of entries of any type all count):
    /// the main pass reads the whole stream. An extraction also copies files for hard links, as the run decides it
    /// (<see cref="TarLinks"/>): a copy of a file it writes is that file's size again, and links to files it does not
    /// write make one more pass, from the start to the end of the furthest such file's data. A test hands links on
    /// without data.</summary>
    protected override long DecodedBeyond(List<ForeignEntry> chosen, Func<ForeignEntry, string?> selected, ISet<int> counted,
        IReadOnlySet<int> notWritten, bool writes)
    {
        if (_dataStarts is not { } starts) return 0;
        long sizes = 0;
        foreach (int i in counted) sizes = LimitGuard.Add(sizes, SizeOf(i));
        long work = Math.Max(0, _decodedLength - sizes);
        if (!writes) return work;
        var decoded = chosen.Select(e => e.Index).ToHashSet();
        var links = new TarLinks(e => decoded.Contains(e.Index) ? selected(e) : null, notWritten, writes, GuardedExtractor.MaxCopies);
        int furthest = -1;
        var pending = new List<(ForeignEntry, TarLinks.Decision)>();
        foreach (var e in Entries)
        {
            var d = links.Next(e);
            if (d.Step == TarLinks.Step.Copy) work = LimitGuard.Add(work, SizeOf(d.Target));
            else if (d.Step is TarLinks.Step.SecondPass or TarLinks.Step.CopyOfSecondPass) pending.Add((e, d));
        }
        foreach (var (_, d, taken) in links.Serve(pending))
        {
            if (!taken) continue;
            if (d.Step == TarLinks.Step.CopyOfSecondPass) work = LimitGuard.Add(work, SizeOf(d.Target));
            else furthest = Math.Max(furthest, d.Target);
        }
        return furthest < 0 ? work : LimitGuard.Add(work, LimitGuard.Add(starts[furthest], SizeOf(furthest)));

        long SizeOf(int index) => Entries[index].HasData ? Math.Max(0, Entries[index].Size ?? 0) : 0;
    }

    /// <summary>The data of the entry at <paramref name="index"/>, from a second pass over the archive (its bytes
    /// counted against the limits again). The result owns the pass.</summary>
    private Stream DataOf(int index, LimitGuard guard)
    {
        var slice = new FileSlice(_handle, 0, FileLength);
        var decoded = new CountingStream(StreamCodecs.Open(_compression, slice, Options.Limits, Name, guard.Token), guard);
        try
        {
            var reader = new TarHeaderReader(decoded);
            for (int i = 0; ; i++)
            {
                if (reader.Next() is null) throw new Osmium.Core.Pipeline.CorruptDataException("damaged data (the archive changed since it was read)");
                if (i == index) return new Owning(reader.OpenData(), decoded);
            }
        }
        catch
        {
            decoded.Dispose();
            throw;
        }
    }

    private sealed class Owning(Stream data, Stream owner) : ReadOnlyStream
    {
        public override int Read(Span<byte> buffer) => data.Read(buffer);

        protected override void Dispose(bool disposing)
        {
            if (disposing) owner.Dispose();
            base.Dispose(disposing);
        }
    }

    protected override IReadOnlyList<ArchiveDetail> Describe()
    {
        var d = new List<ArchiveDetail> { new("Format", FormatName) };
        if (ItemsComplete)
        {
            d.Add(new("Files", Count(Entries.Count(e => e.HasData))));
            d.Add(new("Folders", Count(Entries.Count(e => e.Type == EntryType.Directory))));
            if (_links > 0) d.Add(new("Links", $"{Count(_links)} (not extracted)"));
            if (_specials > 0) d.Add(new("Other entries", $"{Count(_specials)} (not extracted)"));
            if (TotalSize is { } total) d.Add(new("Original size", Bytes(total)));
        }
        d.Add(new("Archive size", Bytes(FileLength)));
        if (_layout is { Detail.Length: > 0 }) d.Add(new("Compressed data", _layout.Detail));
        d.Add(new("Checksums", _compression switch
        {
            StreamCompression.None => "none (TAR stores none)",
            _ when _layout is { Unchecked: true } => $"none for the files; part of the {StreamCodecs.Name(_compression)} data has no check",
            _ => $"none for the files; the {StreamCodecs.Name(_compression)} data is checked",
        }));
        return d;
    }

    public override void Dispose() => _handle.Dispose();
}
