using System.Buffers.Binary;
using Osmium.Core.Archives;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests.Foreign;

/// <summary>Crafted files in the other formats: opening them ends at once, in a result or a refusal, and memory is
/// charged before a decoder is built.</summary>
public class HostileShapeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs <paramref name="action"/> and fails when it does not finish within 10 seconds.</summary>
    private static T Within<T>(Func<T> action)
    {
        var task = Task.Run(action, Ct);
        Assert.True(task.Wait(TimeSpan.FromSeconds(10), Ct), "the operation did not finish");
        return task.Result;
    }

    private static Exception? Within(Action action) => Within<Exception?>(() =>
    {
        try { action(); return null; }
        catch (Exception e) { return e; }
    });

    [Fact]
    public void AZstdSkippableFrameWhoseSizeWrapsIsRefused()
    {
        using var t = new TempDir();
        var skippable = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(skippable, 0x184D2A50);
        BinaryPrimitives.WriteUInt32LittleEndian(skippable.AsSpan(4), 0xFFFFFFF8);
        string path = ForeignData.Write(t, "x.zst", [.. ForeignData.Zstd(ForeignData.Text(1000)), .. skippable]);
        var e = Within(() => ArchiveSources.Open(path, null, Ct).Dispose());
        Assert.IsType<CorruptDataException>(e);
    }

    private static readonly byte[] LzmaId = [0x03, 0x01, 0x01];

    private static string SevenZip(TempDir t, string name, byte[] lzmaProps, int size = 1000)
    {
        var data = new byte[64];
        var folder = new SevenZipCraft.Folder([new SevenZipCraft.Coder(LzmaId, lzmaProps)], [data], [size], [(size, 0u)]);
        return ForeignData.Write(t, name, SevenZipCraft.Build([folder]));
    }

    private static byte[] LzmaProps(int properties, uint dict = 4096) => [(byte)properties, .. BitConverter.GetBytes(dict)];

    [Fact]
    public void A7zLzmaCoderIsChargedForItsLiteralTables()
    {
        using var t = new TempDir();
        // lc = 8, lp = 4: 3 Ki probabilities << 12, 12 MiB, with a 4 KiB dictionary.
        string path = SevenZip(t, "wide.7z", LzmaProps((0 * 5 + 4) * 9 + 8));
        var limits = ImportLimits.Default with { MemoryBudgetBytes = 8L << 20 };
        using var s = ArchiveSources.Open(path, new ArchiveOpenOptions { Limits = limits }, Ct);
        var r = s.Test(null, null, Ct);
        Assert.Contains(r.Errors, e => e.Contains("needs more memory", StringComparison.Ordinal));
    }

    [Fact]
    public void A7zLzmaPropertiesByteOutOfRangeIsDamage()
    {
        using var t = new TempDir();
        string path = SevenZip(t, "props.7z", LzmaProps(225));
        using var s = ArchiveSources.Open(path, null, Ct);
        var r = s.Test(null, null, Ct);
        Assert.Contains(r.Errors, e => e.Contains("LZMA properties", StringComparison.Ordinal));
    }

    private static Exception? Open7z(TempDir t, byte[]? names = null, byte[]? fileProperties = null)
    {
        string path = ForeignData.Write(t, "h.7z", SevenZipCraft.Build([SevenZipCraft.Plain("abc"u8.ToArray())], names: names, fileProperties: fileProperties));
        try { ArchiveSources.Open(path, null, Ct).Dispose(); return null; }
        catch (Exception e) { return e; }
    }

    [Fact]
    public void A7zNamesPropertyWithBytesLeftOverIsDamage()
    {
        using var t = new TempDir();
        Assert.IsType<CorruptDataException>(Open7z(t, names: [0, .. System.Text.Encoding.Unicode.GetBytes("a\0"), 0x41, 0x00]));
    }

    [Fact]
    public void A7zNameThatIsNotValidUtf16OpensWithAReplacementCharacterAndAWarning()
    {
        using var t = new TempDir();
        // A lone high surrogate, as Windows allows in file names; the archive's other parts are sound.
        string path = ForeignData.Write(t, "h.7z", SevenZipCraft.Build([SevenZipCraft.Plain("abc"u8.ToArray())], names: [0, 0x00, 0xD8, 0x41, 0x00, 0x00, 0x00]));
        using var s = ArchiveSources.Open(path, null, Ct);
        Assert.Equal("\uFFFDA", s.Items.Single().Path);
        Assert.Contains(s.Warnings, w => w.Contains("not valid UTF-16", StringComparison.Ordinal));
        var r = s.Extract(t.Sub("out"), new ArchiveExtractRequest(), null, Ct);
        Assert.Equal(1, r.FilesOk);
        Assert.Equal("abc", File.ReadAllText(Path.Combine(t.Sub("out"), "\uFFFDA")));
    }

    [Fact]
    public void A7zWithExternalAttributesIsReportedAsUnsupported()
    {
        using var t = new TempDir();
        // Attributes (0x15), 3 bytes: all defined, then "external" with a data index.
        Assert.IsType<NotSupportedException>(Open7z(t, fileProperties: [0x15, 0x03, 0x01, 0x01, 0x00]));
    }

    [Fact]
    public void A7zSolidPrefixNobodySelectedCountsInTheExpansionCheckBeforeDecoding()
    {
        using var t = new TempDir();
        var big = new byte[20 << 20];
        var small = "x"u8.ToArray();
        var lzma = SevenZipCraft.Lzma([.. big, .. small]);
        var folder = lzma with { Files = [SevenZipCraft.Checked(big), SevenZipCraft.Checked(small)], UnpackCrc = null };
        string path = ForeignData.Write(t, "solid.7z", SevenZipCraft.Build([folder]));
        var limits = ImportLimits.Default with { ExpansionFloorBytes = 1 << 20, MaxExpansionRatio = 10 };
        using var s = ArchiveSources.Open(path, new ArchiveOpenOptions { Limits = limits }, Ct);
        var e = Assert.Throws<ExpansionLimitException>(() => s.Test(i => i.Path == "f1.bin", null, Ct));
        Assert.Equal(big.Length + small.Length, e.OutputBytes);
    }

    [Fact]
    public void A7zDamagedFileSkippedAsExistingIsReportedWhenItIsReadToReachALaterOne()
    {
        using var t = new TempDir();
        byte[] a = "first"u8.ToArray(), b = "second"u8.ToArray(), c = "third"u8.ToArray();
        var folder = SevenZipCraft.Plain(a, b, c) with { Files = [SevenZipCraft.Checked(a), (b.Length, 12345u), SevenZipCraft.Checked(c)] };
        string path = ForeignData.Write(t, "skip.7z", SevenZipCraft.Build([folder]));
        string dest = t.Sub("out");
        Directory.CreateDirectory(dest);
        File.WriteAllBytes(Path.Combine(dest, "f1.bin"), b);
        using var s = ArchiveSources.Open(path, null, Ct);
        var r = s.Extract(dest, new ArchiveExtractRequest { Overwrite = Osmium.Core.Container.OverwriteMode.Skip }, null, Ct);
        Assert.Equal(1, r.SkippedExisting);
        Assert.Contains(r.Errors, e => e.Contains("f1.bin", StringComparison.Ordinal) && e.Contains("CRC", StringComparison.Ordinal));
        // Skipped as the last of its block, it is not read at all: nothing reports on it.
        File.WriteAllBytes(Path.Combine(dest, "f2.bin"), c);
        r = s.Extract(dest, new ArchiveExtractRequest { Overwrite = Osmium.Core.Container.OverwriteMode.Skip }, null, Ct);
        Assert.Equal((3, 0), (r.SkippedExisting, r.Errors.Count));
    }

    [Fact]
    public void A7zTestChecksTheStoredDataOfALink()
    {
        using var t = new TempDir();
        byte[] a = "file"u8.ToArray(), target = "file.txt"u8.ToArray();
        var folder = SevenZipCraft.Plain(a, target) with { Files = [SevenZipCraft.Checked(a), (target.Length, 12345u)] };
        uint link = 0x8000 | (0xA1FFu << 16), plain = 0x8000 | (0x81A4u << 16);
        byte[] attributes = [0x15, 10, 1, 0, .. BitConverter.GetBytes(plain), .. BitConverter.GetBytes(link)];
        string path = ForeignData.Write(t, "link.7z", SevenZipCraft.Build([folder], fileProperties: attributes));
        using var s = ArchiveSources.Open(path, null, Ct);
        Assert.True(s.Items[1].IsLink);
        var r = s.Test(null, null, Ct);
        Assert.Contains(r.Errors, e => e.Contains("f1.bin", StringComparison.Ordinal) && e.Contains("CRC", StringComparison.Ordinal));
    }

    [Fact]
    public void AZipEntryWithAnXzBlockOsmiumCannotReadIsUnsupportedAndTheRestExtracts()
    {
        // multiblock.xz: its second block starts at 12 + 216; its header names LZMA2 (0x21), changed to an unknown filter.
        var xz = File.ReadAllBytes(ForeignData.Fixture("xz", "multiblock.xz"));
        const int second = 228;
        Assert.Equal(0x21, xz[second + 2]);
        xz[second + 2] = 0x22;
        int headerSize = (xz[second] + 1) * 4;
        BinaryPrimitives.WriteUInt32LittleEndian(xz.AsSpan(second + headerSize - 4), System.IO.Hashing.Crc32.HashToUInt32(xz.AsSpan(second, headerSize - 4)));
        var z = new ZipCraft();
        var item = z.Add("numbers.txt", new byte[1092], deflate: false);
        item.Method = 95;
        item.Stored = xz;
        z.Add("after.txt", "after"u8.ToArray());
        using var t = new TempDir();
        using var s = ArchiveSources.Open(ForeignData.Write(t, "xz.zip", z.Build()), null, Ct);
        string dest = t.Sub("out");
        var r = s.Extract(dest, new ArchiveExtractRequest(), null, Ct);
        Assert.Equal(1, r.SkippedUnsupported);
        Assert.Equal(1, r.FilesOk);
        Assert.Equal("after"u8.ToArray(), File.ReadAllBytes(Path.Combine(dest, "after.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "numbers.txt")));
    }

    [Fact]
    public void AuthenticatingTheRestOfAnAesEntryObservesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var aes = new Osmium.Core.Archives.Foreign.Zip.WinZipAesStream(new MemoryStream(new byte[(64 << 20) + 10]), new byte[32], new byte[32], 64 << 20, cts.Token);
        Assert.ThrowsAny<OperationCanceledException>(aes.Finish);
    }

    private sealed class Tracked(byte[] data) : MemoryStream(data)
    {
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData("zst")]
    [InlineData("xz")]
    public void ADecoderThatCannotBeBuiltDisposesItsInput(string kind)
    {
        var c = kind == "zst" ? Osmium.Core.Archives.Foreign.Compression.StreamCompression.Zstd : Osmium.Core.Archives.Foreign.Compression.StreamCompression.Xz;
        var input = new Tracked(kind == "zst" ? [0x28, 0xB5, 0x2F, 0xFD, 0xFF, 0xFF] : [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, 0, 0]);
        Assert.ThrowsAny<Exception>(() => Osmium.Core.Archives.Foreign.Compression.StreamCodecs.Open(c, input, ImportLimits.Default, "x", Ct));
        Assert.True(input.Disposed);
    }

    [Theory]
    [InlineData(14, new byte[] { 9, 20, 4, 0 })] // LZMA whose properties are not 5 bytes
    [InlineData(98, new byte[] { 0x04, 0x20 })] // PPMd with the model frozen when full
    [InlineData(1, new byte[0])] // Shrink
    public void AZipDecoderThatCannotBeBuiltDisposesTheDecryptingStreamBelowIt(int method, byte[] head)
    {
        var below = new Tracked([.. head, .. new byte[64]]);
        var r = new Osmium.Core.Archives.Foreign.Zip.ZipRecord { Method = (ushort)method, CompressedSize = head.Length + 64, UncompressedSize = 100 };
        Assert.ThrowsAny<Exception>(() => Osmium.Core.Archives.Foreign.Zip.ZipSource.Decoder(r, below, "x", null, ImportLimits.Default, Ct));
        Assert.True(below.Disposed);
    }

    [Fact]
    public void A7zCoderThatCannotBeBuiltDisposesTheDecryptingCoderBelowIt()
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "a.7z");
        File.WriteAllBytes(path, new byte[32 + 16]);
        // LZMA (with a properties byte out of range) over AES over the one packed stream.
        var f = new Osmium.Core.Archives.Foreign.SevenZip.SzFolder
        {
            Coders =
            [
                new() { MethodId = [0x03, 0x01, 0x01], Props = [230, 0, 0, 1, 0] },
                new() { MethodId = [0x06, 0xF1, 0x07, 0x01], Props = SevenZipCraft.AesProps(0, [], new byte[16]) },
            ],
            BindPairs = [(0, 1)],
            PackedStreams = [1],
            UnpackSizes = [16, 16],
        };
        var db = new Osmium.Core.Archives.Foreign.SevenZip.SzDatabase { PackSizes = [16], Folders = [f] };
        var aes = new List<Osmium.Core.Archives.Foreign.SevenZip.SevenZipAesStream>();
        using (var handle = File.OpenHandle(path))
            Assert.ThrowsAny<Exception>(() => Osmium.Core.Archives.Foreign.SevenZip.SevenZipDecoder.Open(handle, db, f, ImportLimits.Default, "a.7z", _ => new byte[32], null, aes));
        var decrypting = Assert.Single(aes);
        Assert.False(decrypting.CanRead);
    }

    private static Exception? OpenTar(TempDir t, byte[] tar)
    {
        string path = ForeignData.Write(t, "h.tar", tar);
        try { ArchiveSources.Open(path, null, Ct).Dispose(); return null; }
        catch (Exception e) { return e; }
    }

    [Fact]
    public void ATarNumberWithDigitsAfterItsEndIsDamage()
    {
        using var t = new TempDir();
        var e = OpenTar(t, [.. RawTar.Header("a", sizeField: "0000000 0017"u8.ToArray()), .. RawTar.End]);
        Assert.Contains("not a number", e?.Message ?? "");
    }

    [Fact]
    public void ATarSizeInNegativeBase256IsDamage()
    {
        using var t = new TempDir();
        var field = new byte[12];
        field.AsSpan().Fill(0xFF);
        var e = OpenTar(t, [.. RawTar.Header("a", sizeField: field), .. RawTar.End]);
        Assert.Contains("negative TAR size", e?.Message ?? "");
    }

    [Fact]
    public void ATarThatEndsAfterAnExtendedHeaderIsDamage()
    {
        using var t = new TempDir();
        var e = OpenTar(t, [.. RawTar.Pax(("path", "long/name.txt")), .. RawTar.End]);
        Assert.Contains("extended header", e?.Message ?? "");
    }

    [Fact]
    public void ATarLinkThatDeclaresDataIsDamage()
    {
        using var t = new TempDir();
        var e = OpenTar(t, [.. RawTar.Entry(RawTar.Header("l", '2', size: 3, link: "a"), "abc"u8.ToArray()), .. RawTar.End]);
        Assert.Contains("declares data", e?.Message ?? "");
    }

    [Fact]
    public void DataAfterTheEndOfATarIsReported()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "tail.tar", [.. RawTar.Entry(RawTar.Header("a", size: 1), "a"u8.ToArray()), .. RawTar.End, .. "more"u8.ToArray(), .. new byte[508]]);
        using var s = ArchiveSources.Open(path, null, Ct);
        Assert.Contains(s.Warnings, w => w.Contains("after the end", StringComparison.Ordinal));
    }

    private static IArchiveSource OpenZip(TempDir t, ZipCraft z) => ArchiveSources.Open(ForeignData.Write(t, "z.zip", z.Build()), null, Ct);

    private static byte[] Zip64Extra(long size) => [1, 0, 8, 0, .. BitConverter.GetBytes(size)];

    [Fact]
    public void AZipEntryWithTwoLargeSizeFieldsIsDamaged()
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        var item = z.Add("two.txt", "abc"u8.ToArray(), deflate: false);
        item.Size = 0xFFFFFFFF;
        item.LocalSize = 3;
        item.Extra = [.. Zip64Extra(3), .. Zip64Extra(5)];
        item.LocalExtra = [];
        using var s = OpenZip(t, z);
        var r = s.Test(null, null, Ct);
        Assert.Equal(1, r.FilesFailed);
        Assert.Contains(r.Errors, e => e.Contains("two large-size extra fields", StringComparison.Ordinal));
    }

    /// <summary>Old writers keep only the low 16 bits of the entry count and write no large-archive end record.</summary>
    [Theory]
    [InlineData(65_537, true)]
    [InlineData(65_538, false)]
    public void AZipWhoseEntryCountWrappedOpensWhenTheDirectoryAgrees(int entries, bool opens)
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        for (int i = 0; i < entries; i++) z.Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture), [(byte)i], deflate: false);
        z.DeclaredCount = 1;
        string path = ForeignData.Write(t, "many.zip", z.Build());
        if (!opens)
        {
            Assert.IsType<CorruptDataException>(Record.Exception(() => ArchiveSources.Open(path, null, Ct).Dispose()));
            return;
        }
        using var s = ArchiveSources.Open(path, null, Ct);
        Assert.Equal(entries, s.Items.Count);
        Assert.Equal("65536", s.Items[^1].Path);
        var few = ImportLimits.Default with { MaxEntries = 65_536 };
        Assert.IsType<EntryLimitException>(Record.Exception(() => ArchiveSources.Open(path, new ArchiveOpenOptions { Limits = few }, Ct).Dispose()));
    }

    [Fact]
    public void AZipWithMoreCentralRecordsThanItsCountIsDamage()
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        z.Add("a.txt", "a"u8.ToArray());
        z.Add("b.txt", "b"u8.ToArray());
        z.DeclaredCount = 1;
        string path = ForeignData.Write(t, "z.zip", z.Build());
        Assert.IsType<CorruptDataException>(Record.Exception(() => ArchiveSources.Open(path, null, Ct).Dispose()));
    }

    [Fact]
    public void AZipEntryWhoseLocalNameDiffersIsDamaged()
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        z.Add("shown.txt", "a"u8.ToArray()).LocalName = "other.exe"u8.ToArray();
        using var s = OpenZip(t, z);
        var r = s.Test(null, null, Ct);
        Assert.Equal(1, r.FilesFailed);
    }

    [Fact]
    public void AZipFolderEntryWithDataIsReported()
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        z.Add("dir/", "data"u8.ToArray(), deflate: false);
        using var s = OpenZip(t, z);
        Assert.Contains(s.Warnings, w => w.Contains("folder entry that holds data", StringComparison.Ordinal));
    }

    [Fact]
    public void AZipFolderEntryWithAnEmptyDeflateStreamIsNotReported()
    {
        using var t = new TempDir();
        // Java's ZipOutputStream deflates folder entries: an empty stream of 2 bytes, nothing in it.
        var z = new ZipCraft();
        z.Add("META-INF/", [], deflate: true).Stored = [0x03, 0x00];
        z.Add("dir/", [], deflate: false);
        using var s = OpenZip(t, z);
        Assert.Equal(2, s.Items.Count);
        Assert.DoesNotContain(s.Warnings, w => w.Contains("folder entry that holds data", StringComparison.Ordinal));
    }

    [Fact]
    public void AZipModeFieldIsReadOnlyFromUnixHosts()
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        // Made on Windows (NTFS) with stray bits in the high half that would read as a Unix symbolic link.
        var item = z.Add("plain.txt", "a"u8.ToArray());
        item.MadeBy = 10 << 8;
        item.External = 0xA1FFu << 16 | 0x20;
        using var s = OpenZip(t, z);
        Assert.False(s.Items[0].IsLink);
        Assert.Equal(1, s.Test(null, null, Ct).FilesOk);
    }
}
