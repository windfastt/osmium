using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;
using Osmium.Core.Archives;
using Osmium.Core.Container;
using Osmium.Core.Crypto;
using Osmium.Core.Pipeline;
using Osmium.Core.Tests.Foreign;

namespace Osmium.Core.Tests.Fuzz;

/// <summary>
/// Seeded fuzzing of every reader: small valid archives of each format (and the shapes that crafted files take: ZIP64
/// fields given twice, a second central directory, local names that differ, Unix modes from other hosts, TAR fields
/// with digits after their end and archives that end after an extended header, skippable Zstandard frames of the
/// largest size, xz blocks with a filter Osmium cannot read or a dictionary over the budget, 7z coder chains and LZMA
/// properties at their limits, 7z names left over or not valid UTF-16, times and attributes kept outside the header,
/// solid blocks with links and damage in the last file, one format inside another) are changed
/// at random and opened, listed, tested and sometimes extracted. Each case must end within
/// <see cref="FuzzRun.CaseBudget"/>, allocate at most <see cref="MaxAllocated"/>, and end in a result or one of the
/// expected exceptions; a programming-error exception that Osmium's own code threw fails it even when it is reported
/// as damage. <see cref="FuzzRun"/> says how to run longer.
/// </summary>
public class ReaderFuzzTests
{
    private const string Password = "Pässwörd ü";

    /// <summary>The memory budget the cases open archives with, and the most one case may allocate in all.</summary>
    private const long Budget = 64 << 20, MaxAllocated = 768L << 20;

    private static readonly (string, byte[])[] Tree =
        [("a/", []), ("a/one.txt", ForeignData.Text(6000)), ("a/two.bin", ForeignData.Text(1500, 2)), ("a/zero", [])];

    private static readonly Lazy<Dictionary<string, (byte[] Data, string Extension, string? Password)>> Corpus = new(Build);

    public static TheoryData<string> Targets() => [.. Corpus.Value.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The seeds that are valid archives (the others are crafted shapes, which may be refused).</summary>
    public static TheoryData<string> ValidTargets() =>
        [.. Corpus.Value.Keys.Where(k => !k.StartsWith("odd-", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    [Theory]
    [MemberData(nameof(Targets))]
    public void ChangedArchivesFailOnlyAsExpected(string target)
    {
        var (seed, extension, password) = Corpus.Value[target];
        var others = Corpus.Value.Values.Select(v => v.Data).ToList();
        using var t = new TempDir();
        string archive = t.Sub("case" + extension);
        var failures = new List<string>();
        int cases = FuzzRun.Cases;
        for (int i = 0; i < cases && failures.Count < 3; i++)
        {
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            var data = new Mutator(new Random(FuzzRun.CaseSeed(target, i)), others).Mutate(seed);
            File.WriteAllBytes(archive, data);
            string dest = t.Sub("out" + i);
            bool extract = i % 4 == 0;
            if (FuzzRun.Within(() => Exercise(archive, dest, extract, password), MaxAllocated) is { } problem)
            {
                failures.Add($"case {i} ({FuzzRun.Keep(target, i, data, extension)}): {problem}");
                if (problem.StartsWith("did not finish", StringComparison.Ordinal)) break;
            }
            if (Directory.Exists(dest))
                foreach (var f in Directory.GetFiles(dest, "*", SearchOption.AllDirectories))
                    if (f.Contains(".osmium-part-", StringComparison.Ordinal)) failures.Add($"case {i}: a partial file was left: {f}");
        }
        Assert.True(failures.Count == 0, $"{target}, OSMIUM_FUZZ_SEED={FuzzRun.Seed}:\n" + string.Join("\n\n", failures));
    }

    /// <summary>The unmodified seeds open and extract: the corpus is made of valid archives.</summary>
    [Theory]
    [MemberData(nameof(ValidTargets))]
    public void EverySeedIsReadable(string target)
    {
        var (seed, extension, password) = Corpus.Value[target];
        using var t = new TempDir();
        string archive = t.Sub("seed" + extension);
        File.WriteAllBytes(archive, seed);
        using var s = ArchiveSources.Open(archive, new ArchiveOpenOptions { Password = () => password ?? Password }, TestContext.Current.CancellationToken);
        Assert.NotEmpty(s.Items);
        s.Test(null, null, TestContext.Current.CancellationToken);
    }

    private static bool Expected(Exception e) => e is CorruptDataException or InvalidDataException or WrongPasswordException
        or PasswordRequiredException or NotSupportedException or ExpansionLimitException or FreeSpaceException or EntryLimitException
        or KdfMemoryLimitException or KdfCostException or WeakProtectionException;

    private static string? Exercise(string path, string dest, bool extract, string? password)
    {
        Exception? fault = null;
        Archives.Foreign.ForeignErrors.FaultObserver = e => { if (fault is null && MalformedInputTests.OwnFault(e) is not null) fault = e; };
        try
        {
            try
            {
                var limits = ImportLimits.Default with { ExpansionFloorBytes = 64 << 20, MaxExpansionRatio = 1000, MemoryBudgetBytes = Budget };
                using var s = ArchiveSources.Open(path, new ArchiveOpenOptions { Password = () => password ?? Password, Limits = limits });
                _ = s.Items.Count;
                _ = s.Details.Count;
                s.Test(null, null, CancellationToken.None);
                if (extract) s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Overwrite }, null, CancellationToken.None);
            }
            catch (Exception e) when (Expected(e))
            {
                if (OwnFaultInside(e) is { } own) return $"a fault in {MalformedInputTests.OwnFault(own)} was reported as damage: {FuzzRun.Describe(own)}";
            }
            catch (Exception e) { return FuzzRun.Describe(e); }
            return fault is null ? null : $"a fault in {MalformedInputTests.OwnFault(fault)} was taken for damage: {FuzzRun.Describe(fault)}";
        }
        finally { Archives.Foreign.ForeignErrors.FaultObserver = null; }
    }

    /// <summary>A programming-error exception thrown by Osmium's own code that a damage report wraps.</summary>
    private static Exception? OwnFaultInside(Exception e)
    {
        for (var inner = e.InnerException; inner is not null; inner = inner.InnerException)
            if (inner is IndexOutOfRangeException or NullReferenceException or InvalidCastException or ArrayTypeMismatchException
                    or DivideByZeroException or OverflowException or ArgumentException or InvalidOperationException
                && MalformedInputTests.OwnFault(inner) is not null)
                return inner;
        return null;
    }

    // ------------------------------------------------------------ the corpus

    private static Dictionary<string, (byte[], string, string?)> Build()
    {
        var c = new Dictionary<string, (byte[], string, string?)>(StringComparer.Ordinal);
        void Add(string name, byte[] data, string extension, string? password = null) => c.Add(name, (data, extension, password));
        var text = ForeignData.Text(6000);
        var tar = ForeignData.Tar(Tree);

        Add("zip", ForeignData.Zip(Tree), ".zip");
        Add("zip-stored", ForeignData.Zip(Tree, CompressionLevel.NoCompression), ".zip");
        Add("zip-aes", File.ReadAllBytes(ForeignData.Fixture("zip", "aes256.zip")), ".zip", "secret");
        Add("zip-zipcrypto", File.ReadAllBytes(ForeignData.Fixture("zip", "zipcrypto.zip")), ".zip", "secret");
        Add("zip-bzip2", File.ReadAllBytes(ForeignData.Fixture("zip", "bzip2.zip")), ".zip");
        Add("odd-zip-zip64-extra-twice", ZipWithExtra(Zip64Extra(text.Length, ZipCraft.Deflate(text).Length) is var x ? [.. x, .. x] : []), ".zip");
        Add("odd-zip-two-central-directories", [.. ForeignData.Zip(Tree), .. ForeignData.Zip([("b.txt", text)])], ".zip");
        Add("odd-zip-folder-with-data", FolderWithData(), ".zip");
        Add("odd-zip-local-name-differs", LocalNameDiffers(), ".zip");
        Add("odd-zip-unix-mode-from-windows-host", UnixModeFromWindows(), ".zip");
        Add("odd-zip-xz-unknown-filter", ZipOfXz(Xz(text[..2000], filter: 0x22)), ".zip");
        Add("tar", tar, ".tar");
        Add("tar-gnu-long-names", GnuTar(), ".tar");
        Add("odd-tar-size-digits-after-end", DigitAfterSize(tar), ".tar");
        Add("odd-tar-link-with-size", LinkWithSize(), ".tar");
        Add("odd-tar-data-after-end", [.. tar, .. Encoding.ASCII.GetBytes("trailing data after the end marker")], ".tar");
        Add("odd-tar-ends-after-pax", [.. tar[..^1024], .. RawTar.Pax(("path", "a/after.txt")), .. RawTar.End], ".tar");
        Add("odd-tar-ends-after-long-name", [.. tar[..^1024], .. LongName(string.Concat(Enumerable.Repeat("long-name/", 12)) + "x.txt"), .. RawTar.End], ".tar");
        Add("tar.gz", ForeignData.GZip(tar), ".gz");
        Add("tar.bz2", ForeignData.BZip2(tar), ".bz2");
        Add("tar.zst", ForeignData.Zstd(tar), ".zst");
        Add("gz", ForeignData.GZip(text), ".gz");
        Add("gz-two-members", [.. ForeignData.GZip(text[..3000]), .. ForeignData.GZip(text[3000..])], ".gz");
        Add("bz2", ForeignData.BZip2(text), ".bz2");
        Add("bz2-two-streams", [.. ForeignData.BZip2(text[..3000]), .. ForeignData.BZip2(text[3000..])], ".bz2");
        Add("zst", ForeignData.Zstd(text), ".zst");
        Add("zst-skippable-frame", [.. ForeignData.Zstd(text[..3000]), .. Skippable(16), .. ForeignData.Zstd(text[3000..], checksum: false)], ".zst");
        Add("odd-zst-largest-skippable-frame", [.. ForeignData.Zstd(text), .. SkippableHeader(0xFFFFFFFF), .. new byte[64]], ".zst");
        Add("odd-zst-wrapping-skippable-frame", [.. SkippableHeader(0xFFFFFFF8), .. ForeignData.Zstd(text)], ".zst");
        foreach (var f in new[] { "crc64.xz", "multiblock.xz", "concat.xz", "x86.xz", "delta.xz", "tree.tar.xz" })
            Add("xz-" + f, File.ReadAllBytes(ForeignData.Fixture("xz", f)), ".xz");
        Add("odd-xz-unknown-filter", Xz(text[..2000], filter: 0x22), ".xz");
        Add("odd-xz-dictionary-over-budget", Xz(text[..2000], dictionary: 40, declaredSize: 1L << 30), ".xz");
        Add("7z-copy", SevenZipCraft.Build([SevenZipCraft.Plain(text, ForeignData.Text(900, 3))]), ".7z");
        Add("7z-lzma", SevenZipCraft.Build([LzmaFolder(text)]), ".7z");
        Add("7z-lzma-packed-header", SevenZipCraft.Build([LzmaFolder(text)], SevenZipCraft.Lzma), ".7z");
        Add("7z-aes", SevenZipCraft.Build([SevenZipCraft.Encrypted(Password, SevenZipCraft.AesProps(6, [1, 2, 3, 4], new byte[16]), text)]), ".7z");
        Add("odd-7z-lzma-largest-literal-tables", SevenZipCraft.Build([LzmaFolder(text, propsByte: (4 * 5 + 4) * 9 + 8)]), ".7z");
        Add("odd-7z-eight-coders", SevenZipCraft.Build([CopyChain(text, 8)]), ".7z");
        Add("odd-7z-names-left-over", SevenZipCraft.Build([SevenZipCraft.Plain(text)], names: [0, .. Encoding.Unicode.GetBytes("a.txt\0"), 0x41, 0x00]), ".7z");
        Add("odd-7z-lone-surrogate", SevenZipCraft.Build([SevenZipCraft.Plain(text)], names: [0, 0x00, 0xD8, 0x41, 0x00, 0x00, 0x00]), ".7z");
        Add("odd-7z-external-times", SevenZipCraft.Build([SevenZipCraft.Plain(text)], fileProperties: [0x14, 0x03, 0x01, 0x01, 0x00]), ".7z");
        Add("odd-7z-external-attributes", SevenZipCraft.Build([SevenZipCraft.Plain(text)], fileProperties: [0x15, 0x03, 0x01, 0x01, 0x00]), ".7z");
        Add("odd-7z-solid-with-link", SolidWithLink(text), ".7z");
        Add("odd-7z-damaged-last-file", SevenZipCraft.Build([SevenZipCraft.Plain(text, Tail) with { Files = [SevenZipCraft.Checked(text), (Tail.Length, 12345u)] }]), ".7z");
        foreach (var f in new[] { "lzma2-solid.7z", "bcj2.7z", "ppmd.7z", "delta.7z", "aes-headers.7z" })
            Add("7z-" + f, File.ReadAllBytes(ForeignData.Fixture("7z", f)), ".7z", FixtureTests.PasswordFor(f));
        var osa = Osa("store", "lzma", "text+zstd", "delta+deflate", "x86v2+bzip2", "ppmd", "cm2(mem=16)", "brotli");
        Add("osa", osa, ".osa");
        Add("osa-encrypted", Osa(new OsaWriterOptions { Password = Password, Kdf = KdfParameters.Argon2id(1, 64, 1) }, "lzma", "store"), ".osa");
        Add("osa-with-spare-copies", Osa(new OsaWriterOptions { SpareCopies = SpareCopyPolicy.Always }, "zstd", "store"), ".osa");
        Add("odd-zip-with-osa-tail", [.. ForeignData.Zip(Tree), .. osa], ".zip");
        Add("odd-osa-damaged-magic", [(byte)(osa[0] ^ 0xFF), .. osa.AsSpan(1)], ".osa");
        return c;
    }

    private static byte[] Osa(params string[] pipelines) => Osa(new OsaWriterOptions(), pipelines);

    /// <summary>An .osa archive of one file per pipeline (each in a block of its own) and a folder.</summary>
    private static byte[] Osa(OsaWriterOptions options, params string[] pipelines)
    {
        using var t = new TempDir();
        string path = t.Sub("seed.osa");
        using (var w = new OsaWriter(path, options with { KdfIterations = options.Kdf is null ? 1000 : null }))
        {
            var entries = new List<ArchiveEntry> { new() { Path = "docs", Kind = EntryKind.Directory } };
            for (int i = 0; i < pipelines.Length; i++)
            {
                var data = i % 2 == 0 ? Synthetic.Text(3000, (ulong)i + 1) : Synthetic.HostileText(2000, (ulong)i + 1);
                var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse(pipelines[i], MethodRegistry.Default), data, CodecContext.None);
                int frame = w.WriteBlock(desc, BlockBody.Hash128(data), payload, data.Length);
                entries.Add(new ArchiveEntry
                {
                    Path = $"docs/{i}.txt", Kind = EntryKind.File, Size = data.Length, Segments = [new Segment(frame, 0, data.Length)],
                    Hash = XxHash128.HashToUInt128(data),
                });
            }
            w.Finish(entries);
            w.Commit(overwrite: true);
        }
        return File.ReadAllBytes(path);
    }

    private static byte[] Zip64Extra(long size, long compressed)
    {
        var e = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(e, 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(2), 16);
        BinaryPrimitives.WriteInt64LittleEndian(e.AsSpan(4), size);
        BinaryPrimitives.WriteInt64LittleEndian(e.AsSpan(12), compressed);
        return e;
    }

    private static byte[] ZipWithExtra(byte[] extra)
    {
        var z = new ZipCraft();
        z.Add("a.txt", ForeignData.Text(6000)).Extra = extra;
        z.Add("b.txt", ForeignData.Text(500, 4));
        return z.Build();
    }

    private static byte[] FolderWithData()
    {
        var z = new ZipCraft();
        z.Add("dir/", ForeignData.Text(300), deflate: false).External = 0x10;
        z.Add("dir/a.txt", ForeignData.Text(1000));
        return z.Build();
    }

    private static byte[] LocalNameDiffers()
    {
        var z = new ZipCraft();
        z.Add("shown.txt", ForeignData.Text(1000)).LocalName = "other.exe"u8.ToArray();
        z.Add("b.txt", ForeignData.Text(500, 4));
        return z.Build();
    }

    /// <summary>Made on Windows (NTFS), with high attribute bits that would read as a Unix symbolic link.</summary>
    private static byte[] UnixModeFromWindows()
    {
        var z = new ZipCraft();
        var item = z.Add("plain.txt", ForeignData.Text(1000));
        item.MadeBy = 10 << 8;
        item.External = 0xA1FFu << 16 | 0x20;
        z.Add("b.txt", ForeignData.Text(500, 4));
        return z.Build();
    }

    private static byte[] ZipOfXz(byte[] xz)
    {
        var z = new ZipCraft();
        var item = z.Add("a.txt", ForeignData.Text(2000), deflate: false);
        item.Method = 95;
        item.Stored = xz;
        z.Add("b.txt", ForeignData.Text(500, 4));
        return z.Build();
    }

    private static readonly byte[] Tail = "the last file"u8.ToArray();

    /// <summary>One LZMA solid block of a file, a symbolic link (its target stored as data) and another file.</summary>
    private static byte[] SolidWithLink(byte[] text)
    {
        byte[] target = "f0.bin"u8.ToArray();
        var folder = SevenZipCraft.Lzma([.. text, .. target, .. Tail]) with
        {
            Files = [SevenZipCraft.Checked(text), SevenZipCraft.Checked(target), SevenZipCraft.Checked(Tail)], UnpackCrc = null,
        };
        uint link = 0x8000 | (0xA1FFu << 16), plain = 0x8000 | (0x81A4u << 16);
        byte[] attributes = [0x15, 14, 1, 0, .. BitConverter.GetBytes(plain), .. BitConverter.GetBytes(link), .. BitConverter.GetBytes(plain)];
        return SevenZipCraft.Build([folder], fileProperties: attributes);
    }

    /// <summary>A GNU long-name record for the entry after it.</summary>
    private static byte[] LongName(string name) => RawTar.Entry(RawTar.Header("././@LongLink", 'L', name.Length + 1), [.. Encoding.ASCII.GetBytes(name), 0]);

    /// <summary>An xz file of one block holding <paramref name="data"/> (at most 64 KiB) in one stored LZMA2 chunk, with
    /// a CRC-32 check. <paramref name="filter"/> replaces LZMA2's id in the block header; <paramref name="declaredSize"/>
    /// is the uncompressed size the index gives instead of the real one.</summary>
    private static byte[] Xz(byte[] data, byte filter = 0x21, byte dictionary = 0, long? declaredSize = null)
    {
        var x = new List<byte> { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, 0x00, 0x01 };
        x.AddRange(BitConverter.GetBytes(Crc32.HashToUInt32([0x00, 0x01])));
        byte[] header = [2, 0x00, filter, 0x01, dictionary, 0, 0, 0];
        x.AddRange([.. header, .. BitConverter.GetBytes(Crc32.HashToUInt32(header))]);
        byte[] chunk = [0x01, (byte)((data.Length - 1) >> 8), (byte)(data.Length - 1), .. data, 0x00];
        x.AddRange(chunk);
        while (x.Count % 4 != 0) x.Add(0);
        x.AddRange(BitConverter.GetBytes(Crc32.HashToUInt32(data)));
        var index = new List<byte> { 0x00, 0x01 };
        Varint(index, 12 + chunk.Length + 4);
        Varint(index, declaredSize ?? data.Length);
        while (index.Count % 4 != 0) index.Add(0);
        index.AddRange(BitConverter.GetBytes(Crc32.HashToUInt32([.. index])));
        x.AddRange(index);
        byte[] footer = [.. BitConverter.GetBytes((uint)(index.Count / 4 - 1)), 0x00, 0x01];
        x.AddRange([.. BitConverter.GetBytes(Crc32.HashToUInt32(footer)), .. footer, 0x59, 0x5A]);
        return [.. x];
    }

    private static void Varint(List<byte> to, long v)
    {
        for (; v >= 0x80; v >>= 7) to.Add((byte)(v | 0x80));
        to.Add((byte)v);
    }

    private static byte[] GnuTar()
    {
        var ms = new MemoryStream();
        using (var w = new TarWriter(ms, TarEntryFormat.Gnu, leaveOpen: true))
        {
            string longName = string.Concat(Enumerable.Repeat("long-folder-name/", 9)) + "file.txt";
            w.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, longName) { DataStream = new MemoryStream(ForeignData.Text(2000)) });
            w.WriteEntry(new GnuTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = longName });
        }
        return ms.ToArray();
    }

    private static byte[] LinkWithSize()
    {
        var tar = ForeignData.Tar([("a.txt", ForeignData.Text(512))]);
        // the file becomes a symbolic link that still declares its 512 bytes of data
        int at = Headers(tar).First(h => tar[h + 156] == (byte)'0');
        tar[at + 156] = (byte)'2';
        Encoding.ASCII.GetBytes("a.txt").CopyTo(tar, at + 157);
        return Checksum(tar, at);
    }

    /// <summary>The 6000-byte file's size field with a digit after its terminating NUL ("0000013560", NUL, "7").</summary>
    private static byte[] DigitAfterSize(byte[] tar)
    {
        var copy = (byte[])tar.Clone();
        int at = Headers(copy).First(h => copy.AsSpan(h + 124, 11).SequenceEqual("00000013560"u8));
        "0000013560\u00007"u8.CopyTo(copy.AsSpan(at + 124));
        return Checksum(copy, at);
    }

    /// <summary>The offsets of the header blocks.</summary>
    private static IEnumerable<int> Headers(byte[] tar)
    {
        for (int at = 0; at + 512 <= tar.Length; at += 512)
            if (tar.AsSpan(at + 257, 5).SequenceEqual("ustar"u8)) yield return at;
    }

    private static byte[] Checksum(byte[] tar, int at)
    {
        "        "u8.CopyTo(tar.AsSpan(at + 148));
        int sum = 0;
        for (int i = 0; i < 512; i++) sum += tar[at + i];
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, at + 148);
        return tar;
    }

    private static byte[] SkippableHeader(uint size)
    {
        var h = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0x184D2A5E);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), size);
        return h;
    }

    private static byte[] Skippable(int size) => [.. SkippableHeader((uint)size), .. new byte[size]];

    private static SevenZipCraft.Folder LzmaFolder(byte[] data, int? propsByte = null)
    {
        var f = SevenZipCraft.Lzma(data);
        if (propsByte is { } b) f.Coders[0] = f.Coders[0] with { Props = [(byte)b, .. f.Coders[0].Props!.AsSpan(1)] };
        return f with { Files = [SevenZipCraft.Checked(data)] };
    }

    /// <summary>A folder of <paramref name="count"/> Copy coders, each feeding the next.</summary>
    private static SevenZipCraft.Folder CopyChain(byte[] data, int count) =>
        new([.. Enumerable.Range(0, count).Select(_ => new SevenZipCraft.Coder(SevenZipCraft.CopyId))], [data],
            [.. Enumerable.Repeat((long)data.Length, count)], [SevenZipCraft.Checked(data)],
            Binds: [.. Enumerable.Range(0, count - 1).Select(i => (i, i + 1))]);
}
