using System.Globalization;
using System.IO.Hashing;
using System.Text;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Archives.Foreign.Zip;

/// <summary>One entry as the central directory and its local header describe it.</summary>
internal sealed class ZipRecord
{
    public int Index;
    public byte[] NameBytes = [];
    public string Name = "";
    public ushort VersionMadeBy, Flags, Method, DosTime, DosDate;
    public uint Crc, ExternalAttributes;
    public long CompressedSize, UncompressedSize, LocalOffset;
    public DateTime? ModifiedUtc;
    /// <summary>The time came from an NTFS or Unix extra field (not the DOS fields).</summary>
    public bool ExactTime;
    public int AesStrength, AesVersion;
    public ushort AesMethod;
    // From the local header.
    public long DataStart = -1, RangeEnd = -1;
    public ushort LocalDosTime;
    public string? Damaged, Unsupported;
    public bool Overlaps;

    public bool Encrypted => (Flags & 1) != 0;
    public bool IsAes => Method == 99;
    /// <summary>The compression method, inside the AES wrapper when there is one.</summary>
    public ushort RealMethod => IsAes ? AesMethod : Method;
    public int Host => VersionMadeBy >> 8;
}

/// <summary>
/// Reads a ZIP's end of central directory, central directory and every local header (Osmium's own parser, the only
/// one that decides which bytes an entry is). It refuses multi-disk archives and central-directory encryption,
/// checks the entry count against the limit before any entry is read, and computes every entry's byte range (local
/// header, name, extra field, data, data descriptor): entries whose ranges overlap, the shape of the overlapping-entry
/// bomb, are marked and never decoded.
/// </summary>
internal static class ZipDirectory
{
    public sealed record Result(List<ZipRecord> Records, byte[] Comment, bool Zip64);

    private const uint EocdSig = 0x06054b50, Eocd64Sig = 0x06064b50, Locator64Sig = 0x07064b50, CentralSig = 0x02014b50, LocalSig = 0x04034b50, DescriptorSig = 0x08074b50;

    private static CorruptDataException Corrupt(string why) => new($"damaged data ({why})");

    public static Result Read(FileSlice file, ImportLimits limits, int oemCodePage)
    {
        long length = file.Length;
        int tailLength = (int)Math.Min(length, 22 + 65535 + 20);
        var tail = new byte[tailLength];
        file.ReadAt(length - tailLength, tail);
        int at = -1;
        for (int i = tailLength - 22; i >= 0; i--)
        {
            if (Le.U32(tail, i) != EocdSig) continue;
            int commentLength = Le.U16(tail, i + 20);
            if (i + 22 + commentLength == tailLength) { at = i; break; }
            if (at < 0 && i + 22 + commentLength <= tailLength) at = i;
        }
        if (at < 0) throw Corrupt("the end of the ZIP central directory is missing; the file is truncated or not a ZIP");
        long eocdPos = length - tailLength + at;
        var e = tail.AsSpan(at);
        long disk = Le.U16(e, 4), cdDisk = Le.U16(e, 6), onDisk = Le.U16(e, 8), total = Le.U16(e, 10);
        long cdSize = Le.U32(e, 12), cdOffset = Le.U32(e, 16);
        var comment = e.Slice(22, Math.Min(Le.U16(e, 20), e.Length - 22)).ToArray();
        bool zip64 = false;
        long cdEnd = eocdPos;
        if (total == 0xFFFF || onDisk == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF || disk == 0xFFFF)
        {
            if (eocdPos < 20) throw Corrupt("damaged end record of a large archive");
            var loc = new byte[20];
            file.ReadAt(eocdPos - 20, loc);
            if (Le.U32(loc, 0) == Locator64Sig)
            {
                if (Le.U32(loc, 16) > 1) throw new NotSupportedException("Multi-volume ZIP archives are not supported.");
                long pos = (long)Le.U64(loc, 8);
                if (pos < 0 || pos + 56 > eocdPos) throw Corrupt("damaged end record of a large archive");
                var r = new byte[56];
                file.ReadAt(pos, r);
                if (Le.U32(r, 0) != Eocd64Sig) throw Corrupt("damaged end record of a large archive");
                zip64 = true;
                disk = Le.U32(r, 16);
                cdDisk = Le.U32(r, 20);
                onDisk = (long)Math.Min(Le.U64(r, 24), long.MaxValue);
                total = (long)Math.Min(Le.U64(r, 32), long.MaxValue);
                cdSize = (long)Math.Min(Le.U64(r, 40), long.MaxValue);
                cdOffset = (long)Math.Min(Le.U64(r, 48), long.MaxValue);
                cdEnd = pos;
            }
        }
        if (disk != 0 || cdDisk != 0 || onDisk != total) throw new NotSupportedException("Multi-volume ZIP archives are not supported.");
        LimitGuard.CheckEntryCount(total, limits);
        if (cdSize > cdEnd || total > cdSize / 46) throw Corrupt("the central directory is shorter than its entry count says");
        // Data before the archive (a self-extractor's program) shifts every offset.
        long shift = cdEnd - cdSize - cdOffset;
        if (shift < 0) throw Corrupt("the central directory lies outside the file");
        long cdStart = cdOffset + shift;

        var records = new List<ZipRecord>((int)Math.Min(total, 1 << 16));
        using var cd = new FileSlice(file.Handle, cdStart, cdSize);
        var fixedPart = new byte[46];
        long nameChars = 0;
        var sig = new byte[4];
        bool wrapped = false;
        for (long i = 0; ; i++)
        {
            if (i >= total)
            {
                // More records than the count says. Old writers keep only the low 16 bits of the count and write no
                // large-archive end record; like other tools, the directory is then read to its end (checked below).
                if (cd.Remaining < 4) break;
                cd.ReadExactly(sig);
                cd.Position -= 4;
                if (Le.U32(sig, 0) != CentralSig) break;
                if (zip64) throw Corrupt("the central directory holds more entries than its count says");
                LimitGuard.CheckEntryCount(i + 1, limits);
                wrapped = true;
            }
            if (cd.Remaining < 46) throw Corrupt("the central directory is shorter than its entry count says");
            cd.ReadExactly(fixedPart);
            if (Le.U32(fixedPart, 0) != CentralSig) throw Corrupt("damaged central directory");
            var rec = new ZipRecord
            {
                Index = (int)i,
                VersionMadeBy = Le.U16(fixedPart, 4),
                Flags = Le.U16(fixedPart, 8),
                Method = Le.U16(fixedPart, 10),
                DosTime = Le.U16(fixedPart, 12),
                DosDate = Le.U16(fixedPart, 14),
                Crc = Le.U32(fixedPart, 16),
                CompressedSize = Le.U32(fixedPart, 20),
                UncompressedSize = Le.U32(fixedPart, 24),
                ExternalAttributes = Le.U32(fixedPart, 38),
                LocalOffset = Le.U32(fixedPart, 42),
            };
            int nameLength = Le.U16(fixedPart, 28), extraLength = Le.U16(fixedPart, 30), commentLength = Le.U16(fixedPart, 32);
            long diskStart = Le.U16(fixedPart, 34);
            if (cd.Remaining < nameLength + extraLength + commentLength) throw Corrupt("damaged central directory");
            rec.NameBytes = new byte[nameLength];
            cd.ReadExactly(rec.NameBytes);
            var extra = new byte[extraLength];
            cd.ReadExactly(extra);
            cd.Position += commentLength;
            if ((rec.Flags & 0x2000) != 0) throw new NotSupportedException("This archive encrypts its list of files with a strong-encryption method Osmium cannot read.");
            string? unicodeName = null;
            DateTime? ntfsTime = null, unixTime = null;
            bool zip64Seen = false;
            foreach (var (id, data) in Extras(extra))
            {
                switch (id)
                {
                    case 0x0001:
                    {
                        // Two ZIP64 fields could each give other sizes and offsets: other tools would read either.
                        if (zip64Seen) rec.Damaged = "it has two large-size extra fields";
                        zip64Seen = true;
                        int p = 0;
                        if (rec.UncompressedSize == 0xFFFFFFFF && p + 8 <= data.Length) { rec.UncompressedSize = (long)Math.Min(Le.U64(data, p), long.MaxValue); p += 8; }
                        if (rec.CompressedSize == 0xFFFFFFFF && p + 8 <= data.Length) { rec.CompressedSize = (long)Math.Min(Le.U64(data, p), long.MaxValue); p += 8; }
                        if (rec.LocalOffset == 0xFFFFFFFF && p + 8 <= data.Length) { rec.LocalOffset = (long)Math.Min(Le.U64(data, p), long.MaxValue); p += 8; }
                        if (diskStart == 0xFFFF && p + 4 <= data.Length) diskStart = Le.U32(data, p);
                        break;
                    }
                    case 0x9901 when data.Length >= 7:
                        rec.AesVersion = Le.U16(data, 0);
                        rec.AesStrength = data[4];
                        rec.AesMethod = Le.U16(data, 5);
                        break;
                    case 0x7075 when data.Length >= 5 && data[0] == 1:
                        if (Crc32.HashToUInt32(rec.NameBytes) == Le.U32(data, 1)) unicodeName = Strict(data.AsSpan(5));
                        break;
                    case 0x000A:
                        ntfsTime ??= NtfsTime(data);
                        break;
                    case 0x5455:
                        unixTime ??= UnixTime(data);
                        break;
                }
            }
            if (diskStart != 0) throw new NotSupportedException("Multi-volume ZIP archives are not supported.");
            // Without the UTF-8 flag or a matching Unicode path field: archives made on Unix and macOS store their
            // names in the system's charset, nowadays UTF-8 (Info-ZIP on Linux sets neither), others an OEM code page.
            rec.Name = (rec.Flags & 0x800) != 0 ? Lenient(rec.NameBytes)
                : unicodeName ?? (rec.Host is 3 or 19 && Strict(rec.NameBytes) is { } utf8 ? utf8 : Oem(rec.NameBytes, oemCodePage));
            rec.Name = rec.Name.Replace('\\', '/');
            nameChars += rec.Name.Length;
            if (nameChars * 2 > limits.MemoryBudgetBytes / 4) throw new EntryLimitException("The file list of this archive is larger than Osmium accepts.");
            rec.ExactTime = (ntfsTime ?? unixTime) is not null;
            rec.ModifiedUtc = ntfsTime ?? unixTime ?? DosTime(rec.DosDate, rec.DosTime);
            if (rec.LocalOffset > long.MaxValue - shift) throw Corrupt("damaged central directory");
            rec.LocalOffset += shift;
            records.Add(rec);
        }

        // Read past the count, the directory must end exactly where its size says and hold a number of records whose
        // low 16 bits are the count; anything else may be a second central directory, which other tools read instead.
        if (wrapped && (cd.Remaining != 0 || (records.Count & 0xFFFF) != total))
            throw Corrupt("the central directory holds more entries than its count says");

        ReadLocalHeaders(file, records, cdStart);
        MarkOverlaps(records);
        return new Result(records, comment, zip64);
    }

    private static void ReadLocalHeaders(FileSlice file, List<ZipRecord> records, long cdStart)
    {
        using var local = new FileSlice(file.Handle, 0, file.Length, 512);
        var h = new byte[30];
        foreach (var r in records)
        {
            if (r.Damaged is not null) continue;
            // The AES method without the encryption flag would be read as plain bytes that no CRC or code covers.
            if (r.IsAes && !r.Encrypted) { r.Damaged = "it names AES encryption but is not marked as encrypted"; continue; }
            if (r.LocalOffset + 30 > cdStart) { r.Damaged = "its local header lies outside the entries"; continue; }
            local.ReadAt(r.LocalOffset, h);
            if (Le.U32(h, 0) != LocalSig) { r.Damaged = "its local header is missing"; continue; }
            ushort flags = Le.U16(h, 6), method = Le.U16(h, 8);
            uint crc = Le.U32(h, 14), csize = Le.U32(h, 18), usize = Le.U32(h, 22);
            int nameLength = Le.U16(h, 26), extraLength = Le.U16(h, 28);
            r.LocalDosTime = Le.U16(h, 10);
            long dataStart = r.LocalOffset + 30 + nameLength + extraLength;
            long dataEnd = dataStart + r.CompressedSize;
            if (r.CompressedSize < 0 || dataEnd > cdStart || dataEnd < dataStart) { r.Damaged = "its data runs past the end of the entries"; continue; }
            if (method != r.Method) { r.Damaged = "its local header disagrees with the central directory"; continue; }
            // Tools that read the local headers would name the file otherwise.
            var localName = new byte[nameLength];
            local.ReadAt(r.LocalOffset + 30, localName);
            if (!localName.AsSpan().SequenceEqual(r.NameBytes)) { r.Damaged = "its local header names another file"; continue; }
            if (!r.ExactTime && extraLength > 0)
            {
                // The time is often only in the local header's extra field.
                var extra = new byte[extraLength];
                local.ReadAt(r.LocalOffset + 30 + nameLength, extra);
                foreach (var (id, data) in Extras(extra))
                {
                    var t = id switch { 0x000A => NtfsTime(data), 0x5455 => UnixTime(data), _ => null };
                    if (t is null) continue;
                    r.ModifiedUtc = t;
                    r.ExactTime = true;
                    break;
                }
            }
            bool descriptor = (flags & 8) != 0;
            if (!descriptor && (crc != r.Crc && !(r.IsAes && crc == 0)
                || csize != 0xFFFFFFFF && csize != r.CompressedSize
                || usize != 0xFFFFFFFF && usize != r.UncompressedSize))
            {
                r.Damaged = "its local header disagrees with the central directory";
                continue;
            }
            r.DataStart = dataStart;
            long end = dataEnd;
            if (descriptor) end = Math.Min(cdStart, dataEnd + DescriptorLength(local, r, dataEnd, cdStart, csize == 0xFFFFFFFF));
            r.RangeEnd = end;
        }
    }

    /// <summary>
    /// The length of the data descriptor after an entry's data: optional signature, CRC, then the sizes in 4 or 8 bytes
    /// each. Writers differ on when they use 8, so the form whose values match the central record is taken; when
    /// neither matches, the shorter one, so a streamed entry is never made to overlap the next one.
    /// </summary>
    private static long DescriptorLength(FileSlice local, ZipRecord r, long dataEnd, long cdStart, bool zip64Marked)
    {
        var d = new byte[(int)Math.Clamp(cdStart - dataEnd, 0, 24)];
        if (d.Length > 0) local.ReadAt(dataEnd, d);
        int sig = d.Length >= 4 && Le.U32(d, 0) == DescriptorSig ? 4 : 0;
        bool crcMatches = d.Length >= sig + 4 && Le.U32(d, sig) == r.Crc;
        if (crcMatches && d.Length >= sig + 12 && Le.U32(d, sig + 4) == r.CompressedSize && Le.U32(d, sig + 8) == r.UncompressedSize)
            return sig + 12;
        if (crcMatches && d.Length >= sig + 20 && (long)Le.U64(d, sig + 4) == r.CompressedSize && (long)Le.U64(d, sig + 12) == r.UncompressedSize)
            return sig + 20;
        bool zip64 = r.CompressedSize >= 0xFFFFFFFF || r.UncompressedSize >= 0xFFFFFFFF;
        return sig + (zip64 ? 20 : 12);
    }

    private static DateTime? NtfsTime(byte[] data)
    {
        if (data.Length < 32) return null;
        for (int p = 4; p + 4 <= data.Length;)
        {
            int tag = Le.U16(data, p), size = Le.U16(data, p + 2);
            if (tag == 1 && size >= 24 && p + 12 <= data.Length) return FileTime((long)Le.U64(data, p + 4));
            p += 4 + size;
        }
        return null;
    }

    /// <summary>The extended timestamp's modification time: seconds since 1970 as an unsigned 32-bit number, as
    /// 7-Zip reads it, so times after January 2038 are right.</summary>
    private static DateTime? UnixTime(byte[] data) =>
        data.Length >= 5 && (data[0] & 1) != 0 ? DateTime.UnixEpoch.AddSeconds(Le.U32(data, 1)) : null;

    /// <summary>Entries whose byte ranges overlap another entry's are marked (both of each pair).</summary>
    private static void MarkOverlaps(List<ZipRecord> records)
    {
        ZipRecord? widest = null;
        foreach (var r in records.Where(r => r.DataStart >= 0).OrderBy(r => r.LocalOffset))
        {
            if (widest is not null && r.LocalOffset < widest.RangeEnd)
            {
                r.Overlaps = true;
                widest.Overlaps = true;
            }
            if (widest is null || r.RangeEnd > widest.RangeEnd) widest = r;
        }
    }

    private static IEnumerable<(int Id, byte[] Data)> Extras(byte[] extra)
    {
        var list = new List<(int, byte[])>();
        for (int p = 0; p + 4 <= extra.Length;)
        {
            int id = Le.U16(extra, p), size = Le.U16(extra, p + 2);
            if (p + 4 + size > extra.Length) break;
            list.Add((id, extra.AsSpan(p + 4, size).ToArray()));
            p += 4 + size;
        }
        return list;
    }

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    private static string? Strict(ReadOnlySpan<byte> bytes)
    {
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    private static string Lenient(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    /// <summary>A name without the UTF-8 flag: the system's OEM code page, or code page 437 when it has none.</summary>
    internal static string Oem(byte[] bytes, int codePage)
    {
        ArchiveSources.EnsureCodePages();
        Encoding enc;
        try { enc = Encoding.GetEncoding(codePage); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { enc = Encoding.GetEncoding(437); }
        return enc.GetString(bytes);
    }

    /// <summary>The OEM code page of the system's language (437 for English, 850, 866, 932…).</summary>
    public static int SystemOemCodePage()
    {
        int cp = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
        return cp is 0 or 1 or 65001 ? 437 : cp;
    }

    private static readonly AsyncLocal<TimeZoneInfo?> TimeZoneSeam = new();

    /// <summary>For tests (this async flow only): the zone DOS times are read in instead of the computer's own.</summary>
    internal static TimeZoneInfo? TimeZoneOverride { get => TimeZoneSeam.Value; set => TimeZoneSeam.Value = value; }

    private static DateTime? DosTime(ushort date, ushort time)
    {
        int year = 1980 + (date >> 9), month = (date >> 5) & 15, day = date & 31;
        int hour = time >> 11, minute = (time >> 5) & 63, second = (time & 31) * 2;
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59) return null;
        var local = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
        try { return TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneOverride ?? TimeZoneInfo.Local); }
        catch (ArgumentException) { return DateTime.SpecifyKind(local, DateTimeKind.Utc); }
    }

    private static DateTime? FileTime(long ft)
    {
        try { return ft is > 0 and < 2650467743999999999 ? DateTime.FromFileTimeUtc(ft) : null; }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
