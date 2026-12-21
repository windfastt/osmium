using System.Text;
using Osmium.Core.Archives;

namespace Osmium.Core.Tests.Foreign;

/// <summary>Well-formed archives as common tools write them list and extract as those tools do.</summary>
public class OrdinaryArchiveTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Hello = Encoding.ASCII.GetBytes("hello\n");

    [Fact]
    public void ATarWithADotRootFolderExtractsItsFile()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "dot.tar", ForeignData.Tar([("./", []), ("./hello.txt", Hello)]));
        using var s = ArchiveSources.Open(path, null, Ct);
        string dest = t.Sub("out");
        var r = s.Extract(dest, new ArchiveExtractRequest(), null, Ct);
        Assert.Empty(r.Errors);
        Assert.Equal(0, r.LeftOut);
        Assert.Equal(1, r.FilesOk);
        Assert.Equal(Hello, File.ReadAllBytes(Path.Combine(dest, "hello.txt")));
    }

    [Fact]
    public void AZipWithADotRootFolderExtractsItsFile()
    {
        var z = new ZipCraft();
        z.Add("./", []);
        z.Add("./hello.txt", Hello);
        using var t = new TempDir();
        string path = ForeignData.Write(t, "dot.zip", z.Build());
        using var s = ArchiveSources.Open(path, null, Ct);
        string dest = t.Sub("out");
        var r = s.Extract(dest, new ArchiveExtractRequest(), null, Ct);
        Assert.Empty(r.Errors);
        Assert.Equal(0, r.LeftOut);
        Assert.Equal(Hello, File.ReadAllBytes(Path.Combine(dest, "hello.txt")));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("./")]
    public void A7zWithADotRootFolderExtractsItsFile(string root)
    {
        byte[] archive = SevenZipCraft.Build([SevenZipCraft.Plain(Hello)], emptyFiles: 1, emptyFolders: true,
            name: i => i == 0 ? "./hello.txt" : root);
        using var t = new TempDir();
        string path = ForeignData.Write(t, "dot.7z", archive);
        using var s = ArchiveSources.Open(path, null, Ct);
        Assert.Contains(s.Items, i => i.Path == root.TrimEnd('/') && i.IsDirectory);
        string dest = t.Sub("out");
        var r = s.Extract(dest, new ArchiveExtractRequest(), null, Ct);
        Assert.Empty(r.Errors);
        Assert.Equal(0, r.LeftOut);
        Assert.Equal(0, r.SkippedUnsafe);
        Assert.Equal(1, r.FilesOk);
        Assert.Equal(Hello, File.ReadAllBytes(Path.Combine(dest, "hello.txt")));
    }

    [Fact]
    public void AFileEntryNamedDotIsStillRefused()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "dotfile.tar", ForeignData.Tar([(".", Hello), ("hello.txt", Hello)]));
        using var s = ArchiveSources.Open(path, null, Ct);
        var r = s.Extract(t.Sub("out"), new ArchiveExtractRequest(), null, Ct);
        Assert.Equal(1, r.SkippedUnsafe);
        Assert.Equal(1, r.FilesOk);
    }

    private static byte[] LinkedTar() =>
        [.. RawTar.Entry(RawTar.Header("a.txt", size: Hello.Length), Hello), .. RawTar.Header("b.txt", '1', link: "a.txt"), .. RawTar.End];

    [Fact]
    public void ATarHardLinkWhoseFileIsNotSelectedStillExtracts()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "link.tar", LinkedTar());
        using var s = ArchiveSources.Open(path, null, Ct);
        string dest = t.Sub("out");
        var r = s.Extract(dest, new ArchiveExtractRequest { Select = i => i.Path == "b.txt" }, null, Ct);
        Assert.Equal(0, r.LeftOut);
        Assert.Equal(Hello, File.ReadAllBytes(Path.Combine(dest, "b.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "a.txt")));
    }

    /// <summary>1 MiB of other data, then a small file that is never selected, then <paramref name="links"/> hard links
    /// to it.</summary>
    private static byte[] ManyLinksTar(int links)
    {
        var filler = new byte[1 << 20];
        new Random(3).NextBytes(filler);
        var tar = new List<byte>(RawTar.Entry(RawTar.Header("filler.bin", size: filler.Length), filler));
        tar.AddRange(RawTar.Entry(RawTar.Header("small.txt", size: Hello.Length), Hello));
        for (int i = 0; i < links; i++) tar.AddRange(RawTar.Header($"links/l{i}.txt", '1', link: "small.txt"));
        tar.AddRange(RawTar.End);
        return [.. tar];
    }

    [Fact]
    public void ManyTarHardLinksToAnUnselectedFileReadTheArchiveOnceMore()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "links.tar", ManyLinksTar(40));
        // The main pass and one more fit within 3 times the archive's size; a pass per link would not.
        var limits = ImportLimits.Default with { MaxExpansionRatio = 3, ExpansionFloorBytes = 0, FreeSpaceReserveBytes = 0, FreeSpaceReserveFraction = 0 };
        using var s = ArchiveSources.Open(path, new ArchiveOpenOptions { Limits = limits }, Ct);
        string dest = t.Sub("out");
        var r = s.Extract(dest, new ArchiveExtractRequest { Select = i => i.Path.StartsWith("links/", StringComparison.Ordinal) }, null, Ct);
        Assert.Empty(r.Errors);
        Assert.Equal(0, r.LeftOut);
        var written = Directory.GetFiles(Path.Combine(dest, "links"));
        Assert.Equal(40, written.Length);
        Assert.All(written, f => Assert.Equal(Hello, File.ReadAllBytes(f)));
        Assert.False(File.Exists(Path.Combine(dest, "small.txt")));
    }

    [Fact]
    public void ATarHardLinkWhoseFileIsSkippedStillExtracts()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "link.tar", LinkedTar());
        string dest = t.Sub("out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "a.txt"), "kept");
        using var s = ArchiveSources.Open(path, null, Ct);
        var r = s.Extract(dest, new ArchiveExtractRequest { Overwrite = Osmium.Core.Container.OverwriteMode.Skip }, null, Ct);
        Assert.Equal(1, r.SkippedExisting);
        Assert.Equal("kept", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.Equal(Hello, File.ReadAllBytes(Path.Combine(dest, "b.txt")));
    }

    [Fact]
    public void ATarPaxTimeBefore1970IsKeptAndWinsOverTheHeader()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "old.tar",
        [
            .. RawTar.Pax(("mtime", "-315619200.5")), .. RawTar.Entry(RawTar.Header("old.txt", size: 1, mtime: 1_700_000_000), "x"u8.ToArray()),
            .. RawTar.Pax(("mtime", "not a time")), .. RawTar.Entry(RawTar.Header("bad.txt", size: 1, mtime: 1_700_000_000), "y"u8.ToArray()),
            .. RawTar.End,
        ]);
        using var s = ArchiveSources.Open(path, null, Ct);
        Assert.Equal(new DateTime(1959, 12, 31, 23, 59, 59, DateTimeKind.Utc), s.Items[0].ModifiedUtc);
        Assert.Null(s.Items[1].ModifiedUtc);
    }

    /// <summary>A 12-byte GNU base-256 field: <paramref name="value"/> in two's complement, big-endian.</summary>
    private static byte[] Base256(long value)
    {
        var f = new byte[12];
        f.AsSpan(0, 4).Fill(value < 0 ? (byte)0xFF : (byte)0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(f.AsSpan(4), value);
        f[0] |= 0x80;
        return f;
    }

    [Fact]
    public void AGnuTarFileDatedBefore1970Opens()
    {
        using var t = new TempDir();
        // GNU tar writes a time before 1970 in base-256, two's complement: the field starts with 0xFF.
        string path = ForeignData.Write(t, "old.tar",
        [
            .. RawTar.Entry(RawTar.Header("old.txt", size: 1, mtimeField: Base256(-315619200)), "x"u8.ToArray()),
            .. RawTar.Entry(RawTar.Header("new.txt", size: 1, mtimeField: Base256(1_700_000_000)), "y"u8.ToArray()),
            .. RawTar.End,
        ]);
        using var s = ArchiveSources.Open(path, null, Ct);
        Assert.Equal(new DateTime(1960, 1, 1, 0, 0, 0, DateTimeKind.Utc), s.Items[0].ModifiedUtc);
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(1_700_000_000), s.Items[1].ModifiedUtc);
        var r = s.Extract(t.Sub("out"), new ArchiveExtractRequest(), null, Ct);
        Assert.Equal(2, r.FilesOk);
    }

    [Fact]
    public void ATarNameWithBackslashesListsWithFolderSeparators()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "dos.tar", [.. RawTar.Entry(RawTar.Header("dir\\file.txt", size: 1), "x"u8.ToArray()), .. RawTar.End]);
        using var s = ArchiveSources.Open(path, null, Ct);
        Assert.Equal("dir/file.txt", s.Items.Single().Path);
    }

    [Fact]
    public void AStarHeaderHasA131BytePrefix()
    {
        using var t = new TempDir();
        string prefix = new('p', 131);
        var header = RawTar.Header("name.txt", size: 1, prefix: prefix, star: true, starAtime: "14000000000\0"u8.ToArray());
        string path = ForeignData.Write(t, "star.tar", [.. RawTar.Entry(header, "x"u8.ToArray()), .. RawTar.End]);
        using var s = ArchiveSources.Open(path, null, Ct);
        Assert.Equal(prefix + "/name.txt", s.Items.Single().Path);
    }

    [Fact]
    public void A7zDeletionMarkerIsNotListedAsAFileAndTestWarnsAboutIt()
    {
        using var t = new TempDir();
        // f0.bin has data; f1.bin is an empty stream marked as a deletion (property 0x10, one bit for one empty stream).
        string path = ForeignData.Write(t, "anti.7z", SevenZipCraft.Build([SevenZipCraft.Plain(Hello)], emptyFiles: 1, fileProperties: [0x10, 0x01, 0x80]));
        using var s = ArchiveSources.Open(path, null, Ct);
        var marker = s.Items.Single(i => i.Path == "f1.bin");
        Assert.True(marker.IsSpecial);
        Assert.Null(marker.Size);
        var r = s.Test(null, null, Ct);
        Assert.Equal(1, r.FilesOk);
        Assert.Contains(r.Warnings, w => w.Contains("f1.bin", StringComparison.Ordinal) && w.Contains("deletion marker", StringComparison.Ordinal));
        var x = s.Extract(t.Sub("out"), new ArchiveExtractRequest(), null, Ct);
        Assert.Equal(r.Warnings, x.Warnings);
    }

    [Fact]
    public void AGzipFileTakesTheTimeInItsHeader()
    {
        using var t = new TempDir();
        var gz = ForeignData.GZip(Hello);
        BitConverter.GetBytes(1_600_000_000u).CopyTo(gz, 4);
        string stamped = ForeignData.Write(t, "stamped.txt.gz", gz);
        using (var s = ArchiveSources.Open(stamped, null, Ct))
            Assert.Equal(DateTime.UnixEpoch.AddSeconds(1_600_000_000), s.Items[0].ModifiedUtc);
        // No time in the header (0): the file's own time.
        BitConverter.GetBytes(0u).CopyTo(gz, 4);
        string plain = ForeignData.Write(t, "plain.txt.gz", gz);
        var when = new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(plain, when);
        using (var s = ArchiveSources.Open(plain, null, Ct))
            Assert.Equal(when, s.Items[0].ModifiedUtc);
    }

    [Theory]
    [InlineData("xz")]
    [InlineData("zst")]
    public void TheLayoutScanIsNotCountedAsArchiveBytesRead(string kind)
    {
        using var t = new TempDir();
        string path = kind == "xz" ? ForeignData.Fixture("xz", "crc64.xz") : ForeignData.Write(t, "a.zst", ForeignData.Zstd(Noise(300_000)));
        using var handle = File.OpenHandle(path);
        long length = RandomAccess.GetLength(handle);
        var slice = new Osmium.Core.Archives.Foreign.FileSlice(handle, 0, length);
        long counted = 0;
        slice.OnRead = n => counted += n;
        var c = kind == "xz" ? Osmium.Core.Archives.Foreign.Compression.StreamCompression.Xz : Osmium.Core.Archives.Foreign.Compression.StreamCompression.Zstd;
        using (var decoded = Osmium.Core.Archives.Foreign.Compression.StreamCodecs.Open(c, slice, ImportLimits.Default, "x", Ct))
            decoded.CopyTo(Stream.Null);
        // At most the file once (the decoding may skip the headers and index the scan has read).
        Assert.InRange(counted, length / 2, length);
        Assert.Equal(counted, slice.BytesRead);
    }

    private static byte[] Noise(int n)
    {
        var b = new byte[n];
        new Random(7).NextBytes(b);
        return b;
    }

    private static IArchiveSource OpenZip(TempDir t, ZipCraft z) => ArchiveSources.Open(ForeignData.Write(t, "z.zip", z.Build()), null, Ct);

    private static byte[] UnixTime(uint seconds) => [0x55, 0x54, 5, 0, 1, .. BitConverter.GetBytes(seconds)];

    [Fact]
    public void AZipExtendedTimestampAfter2038ReadsRight()
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        z.Add("late.txt", Hello).Extra = UnixTime(3_000_000_000);
        using var s = OpenZip(t, z);
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(3_000_000_000), s.Items[0].ModifiedUtc);
    }

    [Fact]
    public void AZipTimeOnlyInTheLocalHeaderIsUsed()
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        z.Add("local.txt", Hello).LocalExtra = UnixTime(1_600_000_000);
        using var s = OpenZip(t, z);
        Assert.Equal(DateTime.UnixEpoch.AddSeconds(1_600_000_000), s.Items[0].ModifiedUtc);
    }

    [Fact]
    public void AStreamedZipEntryWithAShortDescriptorBesideANormalOneIsNotOverlapping()
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        var streamed = z.Add("streamed.txt", Hello, deflate: false, flags: 8);
        // The local header marks ZIP64 sizes, but the descriptor that follows is the short form.
        streamed.LocalSize = streamed.LocalPacked = 0xFFFFFFFF;
        streamed.After = [.. BitConverter.GetBytes(0x08074b50u), .. BitConverter.GetBytes(streamed.Crc), .. BitConverter.GetBytes((uint)Hello.Length), .. BitConverter.GetBytes((uint)Hello.Length)];
        z.Add("next.txt", Hello, deflate: false);
        using var s = OpenZip(t, z);
        var r = s.Test(null, null, Ct);
        Assert.Equal(2, r.FilesOk);
        Assert.Equal(0, r.LeftOut);
    }

    [Fact]
    public void EncryptedZipFolderAndLinkEntriesAreListedAsEncrypted()
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        z.Add("dir/", [], deflate: false, flags: 1);
        var link = z.Add("link", "target"u8.ToArray(), deflate: false, flags: 1);
        link.MadeBy = 3 << 8;
        link.External = 0xA1FFu << 16;
        using var s = OpenZip(t, z);
        Assert.All(s.Items, i => Assert.True(i.Encrypted, i.Path));
    }

    [Fact]
    public void ZipPpmdWithAFrozenModelIsUnsupportedNotDamaged()
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        var item = z.Add("frozen.txt", Hello, deflate: false);
        item.Method = 98;
        // order 8, 16 MiB, restore method 2 (freeze), then data.
        ushort props = (ushort)((8 - 1) | (15 << 4) | (2 << 12));
        item.Stored = [.. BitConverter.GetBytes(props), 0, 0, 0, 0];
        using var s = OpenZip(t, z);
        var r = s.Test(null, null, Ct);
        Assert.Equal(1, r.SkippedUnsupported);
        Assert.Equal(0, r.FilesFailed);
    }
}
