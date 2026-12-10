using System.IO.Hashing;
using Osmium.Core.Archives;
using Osmium.Core.Archives.Foreign;
using Osmium.Core.Container;
using Osmium.Core.Pipeline;
using Osmium.Core.Tests.Foreign;
using static Osmium.Core.Tests.ExtractSafetyTests;

namespace Osmium.Core.Tests;

/// <summary>
/// The checks before and while extracting count what is really written: the blocks that must be decoded, the space
/// files take on the volume, and only entries that will be written; a folder that cannot be made, and every file of a
/// damaged block, is reported as left out.
/// </summary>
public class ExtractLimitsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string P(TempDir t, params string[] parts) => Path.Combine([t.Path, .. parts]);

    private static ImportLimits NoReserve => new() { FreeSpaceReserveBytes = 0, FreeSpaceReserveFraction = 0 };

    private static readonly (string Path, byte[]? Data)[] Tree =
    [
        ("in", null), ("in/docs", null), ("in/docs/a.txt", Data("a")), ("in/docs/b.txt", Data("b")), ("in/empty", null), ("in/notes.txt", Data("notes")),
    ];

    private static string Make(TempDir t, string kind)
    {
        string path = P(t, "archive." + kind);
        var named = Tree.Select(e => (Name: e.Data is null ? e.Path + "/" : e.Path, Data: e.Data ?? [])).ToList();
        switch (kind)
        {
            case "osa": Write(path, Tree); break;
            case "zip": File.WriteAllBytes(path, ForeignData.Zip(named)); break;
            default: File.WriteAllBytes(path, ForeignData.Tar(named)); break;
        }
        return path;
    }

    private static List<string> FilesUnder(string root) => !Directory.Exists(root) ? []
        : Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToList();

    [Theory]
    [InlineData("osa")]
    [InlineData("zip")]
    [InlineData("tar")]
    public void ExtractsExactlyTheEntriesItsIndicesName(string kind)
    {
        using var t = new TempDir();
        using var s = ArchiveSources.Open(Make(t, kind), ct: Ct);
        int Index(string path) => s.Items.Single(i => i.Path.TrimEnd('/') == path).Index;
        // Select is ignored when Indices is set; a folder index selects that folder alone; unknown indices are ignored.
        var res = s.Extract(P(t, "out"), new ArchiveExtractRequest
        {
            Indices = new HashSet<int> { Index("in/docs/a.txt"), Index("in/notes.txt"), Index("in/empty"), -1, 9999 },
            Select = _ => false,
        }, null, Ct);
        Assert.Equal(2, res.FilesOk);
        Assert.Equal(["in/docs/a.txt", "in/notes.txt"], FilesUnder(P(t, "out")));
        Assert.True(Directory.Exists(P(t, "out", "in", "empty")));

        var none = s.Extract(P(t, "none"), new ArchiveExtractRequest { Indices = new HashSet<int>() }, null, Ct);
        Assert.Equal((0, 0), (none.FilesOk, none.LeftOut));
        Assert.Empty(FilesUnder(P(t, "none")));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("in//docs")]
    [InlineData("/in")]
    public void AStripPrefixWithAnEmptyPartIsRefused(string prefix)
    {
        using var t = new TempDir();
        foreach (var kind in new[] { "osa", "zip" })
        {
            using var s = ArchiveSources.Open(Make(t, kind), ct: Ct);
            Assert.Throws<ArgumentException>(() => s.Extract(P(t, "out-" + kind), new ArchiveExtractRequest { StripPrefix = prefix }, null, Ct));
            Assert.False(Directory.Exists(P(t, "out-" + kind)));
        }
    }

    [Fact]
    public void EveryFileOfADamagedBlockIsReportedByItsPath()
    {
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("one.txt", Data("the first file's bytes")), ("two.txt", Data("the second file's bytes"))]);
        var bytes = File.ReadAllBytes(archive);
        bytes[bytes.AsSpan().IndexOf("first file"u8)] ^= 1;
        File.WriteAllBytes(archive, bytes);
        using var r = OsaReader.Open(archive);
        var x = Extractor.Extract(r, P(t, "out"), null, null, null, Ct);
        Assert.Contains("one.txt: not extracted: block 0 is damaged", x.Errors);
        Assert.Contains("two.txt: not extracted: block 0 is damaged", x.Errors);
        var test = Extractor.Test(r, null, Ct);
        Assert.Contains("one.txt: not verified: block 0 is damaged", test.Errors);
    }

    [Fact]
    public void AFolderEntryThatCannotBeMadeCountsAsLeftOut()
    {
        using var t = new TempDir();
        string tooLong = new('f', 256); // a name no file system takes
        string archive = Write(P(t, "a.osa"), [(tooLong, null), ("ok.txt", Data("ok"))]);
        using var s = ArchiveSources.Open(archive, ct: Ct);
        var res = s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct);
        Assert.Equal(1, res.FilesOk);
        Assert.Equal(1, res.FoldersFailed);
        Assert.Equal(1, res.LeftOut);
    }

    [Fact]
    public void AFolderEntryOfAnotherFormatThatCannotBeMadeCountsAsLeftOut()
    {
        using var s = new GuardedExtractorTests.Setup();
        // A file appears where the folder goes after the destination was planned.
        var first = MemoryEntry.File("first.txt", "first") with { OnRead = _ => File.WriteAllText(s.At("later"), "in the way") };
        var r = s.Extract([first, MemoryEntry.Folder("later/")]);
        Assert.Equal(1, r.FoldersFailed);
        Assert.Equal(1, r.LeftOut);
    }

    /// <summary>An .osa whose one zstd block decodes to <paramref name="zeros"/> bytes, holding a 1-byte file and the rest.</summary>
    private static string Bomb(TempDir t, int zeros)
    {
        string path = P(t, "bomb.osa");
        var raw = new byte[zeros];
        using var w = new OsaWriter(path, new OsaWriterOptions { SpareThreshold = long.MaxValue });
        var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse("zstd(level=3)", MethodRegistry.Default), raw, CodecContext.None);
        int frame = w.WriteBlock(desc, BlockBody.Hash128(raw), payload, raw.Length);
        w.Finish(
        [
            new ArchiveEntry { Path = "tiny.bin", Kind = EntryKind.File, Size = 1, Segments = [new Segment(frame, 0, 1)], Hash = XxHash128.HashToUInt128(raw.AsSpan(0, 1)) },
            new ArchiveEntry { Path = "rest.bin", Kind = EntryKind.File, Size = zeros - 1, Segments = [new Segment(frame, 1, zeros - 1)], Hash = XxHash128.HashToUInt128(raw.AsSpan(1)) },
        ]);
        w.Commit(overwrite: false);
        return path;
    }

    [Fact]
    public void TheExpansionRuleCountsTheBlocksThatMustBeDecoded()
    {
        using var t = new TempDir();
        string bomb = Bomb(t, 8 << 20);
        var limits = NoReserve with { ExpansionFloorBytes = 1 << 20, MaxExpansionRatio = 10 };
        using var s = ArchiveSources.Open(bomb, new ArchiveOpenOptions { Limits = limits }, Ct);
        int tiny = s.Items.Single(i => i.Path == "tiny.bin").Index;
        Assert.Throws<ExpansionLimitException>(() => s.Extract(P(t, "out"), new ArchiveExtractRequest { Indices = new HashSet<int> { tiny } }, null, Ct));
        Assert.Throws<ExpansionLimitException>(() => s.Test(i => i.Index == tiny, null, Ct));
        Assert.False(Directory.Exists(P(t, "out")));
    }

    [Fact]
    public void TheFreeSpaceCheckCountsWholeClustersAndOnlyWhatWillBeWritten()
    {
        using var t = new TempDir();
        var items = Enumerable.Range(0, 300).Select(i => ($"f{i:D3}.txt", (byte[]?)Data("x"))).ToList();
        items.Add(("CON.txt", new byte[2 << 20])); // refused: never written, never counted
        string archive = Write(P(t, "a.osa"), items);
        using var s = ArchiveSources.Open(archive, new ArchiveOpenOptions { Limits = NoReserve }, Ct);
        // 300 bytes of files take 300 clusters; the refused 2 MiB entry is not counted.
        using (FreeSpace.Simulate(_ => (300 * 4096 - 1, 1L << 40)))
            Assert.Throws<FreeSpaceException>(() => s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct));
        using (FreeSpace.Simulate(_ => (300 * 4096 + 1, 1L << 40)))
            Assert.Equal(300, s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct).FilesOk);
        // Again with Skip: nothing is left to write, so no space is needed.
        using (FreeSpace.Simulate(_ => (0, 1L << 40)))
            Assert.Equal(300, s.Extract(P(t, "out"), new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip }, null, Ct).SkippedExisting);
    }

    [Fact]
    public void AnUnsafeEntryOfAnotherFormatIsNotCountedForSpace()
    {
        using var t = new TempDir();
        string zip = P(t, "a.zip");
        File.WriteAllBytes(zip, ForeignData.Zip([("ok.txt", Data("ok")), ("../evil.bin", new byte[2 << 20])]));
        using var s = ArchiveSources.Open(zip, new ArchiveOpenOptions { Limits = NoReserve }, Ct);
        using (FreeSpace.Simulate(_ => (1 << 20, 1L << 40)))
        {
            var res = s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct);
            Assert.Equal((1, 1), (res.FilesOk, res.SkippedUnsafe));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEntryOfAnotherFormatThatWillNotBeWrittenIsLeftOutOfTheExpansionCheck(bool skipped)
    {
        // 2 MiB of zeros deflate to a few KiB: far past ten times the archive, which the rule would refuse.
        using var t = new TempDir();
        string zip = P(t, "a.zip");
        string big = skipped ? "big.bin" : "../big.bin";
        File.WriteAllBytes(zip, ForeignData.Zip([("ok.txt", Data("ok")), (big, new byte[2 << 20])]));
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        if (skipped) File.WriteAllText(Path.Combine(dest, "big.bin"), "already there");
        var limits = NoReserve with { ExpansionFloorBytes = 1 << 20, MaxExpansionRatio = 10 };
        using var s = ArchiveSources.Open(zip, new ArchiveOpenOptions { Limits = limits }, Ct);
        // Where it would be written, it counts.
        if (skipped) Assert.Throws<ExpansionLimitException>(() => s.Extract(P(t, "all"), new ArchiveExtractRequest(), null, Ct));
        var res = s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip }, null, Ct);
        Assert.Equal((1, skipped ? 1 : 0, skipped ? 0 : 1), (res.FilesOk, res.SkippedExisting, res.SkippedUnsafe));
        if (skipped) Assert.Equal("already there", File.ReadAllText(Path.Combine(dest, "big.bin")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEncryptedEntryOfAnotherFormatThatWillNotBeWrittenNeedsNoPassword(bool skipped)
    {
        using var t = new TempDir();
        var z = new ZipCraft();
        z.Add("ok.txt", Data("ok"));
        z.AddAes(skipped ? "secret.txt" : "../secret.txt", ForeignData.Text(4000), "pw");
        string zip = ForeignData.Write(t, "a.zip", z.Build());
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        if (skipped) File.WriteAllText(Path.Combine(dest, "secret.txt"), "already there");
        int asked = 0;
        using var s = ArchiveSources.Open(zip, new ArchiveOpenOptions { Password = () => { asked++; return null; } }, Ct);
        var res = s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip }, null, Ct);
        Assert.Equal(0, asked);
        Assert.Equal((1, skipped ? 1 : 0, skipped ? 0 : 1), (res.FilesOk, res.SkippedExisting, res.SkippedUnsafe));
        // Written where it is not already there: then the password is needed.
        if (skipped) Assert.Throws<PasswordRequiredException>(() => s.Extract(P(t, "elsewhere"), new ArchiveExtractRequest(), null, Ct));
    }

    [Fact]
    public void AFileThereUnderAnotherCaseIsSkippedWithoutAPassword()
    {
        // Names of other formats are compared without case on every system: the check before the start plans as the
        // extraction does, so it knows the file is skipped and asks no password for it.
        using var t = new TempDir();
        var z = new ZipCraft();
        z.Add("ok.txt", Data("ok"));
        z.AddAes("secret.txt", ForeignData.Text(4000), "pw");
        string zip = ForeignData.Write(t, "a.zip", z.Build());
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "SECRET.txt"), "already there");
        int asked = 0;
        using var s = ArchiveSources.Open(zip, new ArchiveOpenOptions { Password = () => { asked++; return null; } }, Ct);
        var res = s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip }, null, Ct);
        Assert.Equal(0, asked);
        Assert.Equal((1, 1), (res.FilesOk, res.SkippedExisting));
        Assert.Equal("already there", File.ReadAllText(Path.Combine(dest, "SECRET.txt")));
    }

    [Fact]
    public void EncryptedSevenZipFilesThatAreAllThereAreNeitherDecodedNorAskedFor()
    {
        using var t = new TempDir();
        string archive = ForeignData.Fixture("7z", "aes-nonsolid.7z");
        string dest = P(t, "out");
        using (var first = ArchiveSources.Open(archive, new ArchiveOpenOptions { Password = () => "Pässwörd ü" }, Ct))
            Assert.Equal(0, first.Extract(dest, new ArchiveExtractRequest(), null, Ct).LeftOut);
        int files = Directory.GetFiles(dest, "*", SearchOption.AllDirectories).Length;
        int asked = 0;
        using var s = ArchiveSources.Open(archive, new ArchiveOpenOptions { Password = () => { asked++; return null; } }, Ct);
        var res = s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip }, null, Ct);
        Assert.Equal(0, asked);
        Assert.Equal((0, 0, files), (res.FilesOk, res.FilesFailed, res.SkippedExisting));
    }

    private static ImportLimits Strict => NoReserve with { ExpansionFloorBytes = 1 << 20, MaxExpansionRatio = 10 };

    [Fact]
    public void ASkippedSevenZipFileInABlockOfItsOwnIsNeitherDecodedNorCounted()
    {
        using var t = new TempDir();
        var zeros = new byte[2 << 20];
        string path = ForeignData.Write(t, "a.7z", SevenZipCraft.Build(
            [SevenZipCraft.Lzma(zeros) with { Files = [SevenZipCraft.Checked(zeros)] }, SevenZipCraft.Plain(Data("small"))]));
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "f0.bin"), "already there");
        using var s = ArchiveSources.Open(path, ct: Ct);
        Assert.Throws<ExpansionLimitException>(() => s.Extract(P(t, "all"), new ArchiveExtractRequest { Limits = Strict }, null, Ct));
        var res = s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip, Limits = Strict }, null, Ct);
        Assert.Equal((1, 1), (res.FilesOk, res.SkippedExisting));
        Assert.Equal("already there", File.ReadAllText(Path.Combine(dest, "f0.bin")));
    }

    [Fact]
    public void ASkippedSevenZipFileDecodedToReachALaterOneIsCountedBeforeTheStart()
    {
        using var t = new TempDir();
        var zeros = new byte[2 << 20];
        var small = Data("small");
        string path = ForeignData.Write(t, "a.7z", SevenZipCraft.Build(
            [SevenZipCraft.Lzma([.. zeros, .. small]) with { Files = [SevenZipCraft.Checked(zeros), SevenZipCraft.Checked(small)], UnpackCrc = null }]));
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "f0.bin"), "already there");
        using var s = ArchiveSources.Open(path, ct: Ct);
        Assert.Throws<ExpansionLimitException>(() => s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip, Limits = Strict }, null, Ct));
        Assert.Equal(["f0.bin"], Directory.GetFiles(dest).Select(Path.GetFileName));
    }

    [Fact]
    public void ASkippedTarFileIsStillCountedBeforeTheStartAsItIsDecodedToReachTheRest()
    {
        using var t = new TempDir();
        string path = P(t, "a.tar.gz");
        File.WriteAllBytes(path, ForeignData.GZip(ForeignData.Tar([("ok.txt", Data("ok")), ("big.bin", new byte[2 << 20])])));
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "big.bin"), "already there");
        using var s = ArchiveSources.Open(path, ct: Ct);
        // Refused before anything is written, as when the file was not there.
        Assert.Throws<ExpansionLimitException>(() => s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip, Limits = Strict }, null, Ct));
        Assert.Equal(["big.bin"], Directory.GetFiles(dest).Select(Path.GetFileName));
    }

    [Fact]
    public void ASkippedSevenZipFileDecodedToReachALinkHasItsPasswordCheckedBeforeTheStart()
    {
        // One encrypted solid block: a file and a symbolic link whose target is stored after it. The file is already
        // there; the block is still read for the link, so the password is checked before anything is written.
        using var t = new TempDir();
        byte[] file = new byte[4096], target = "f0.bin"u8.ToArray();
        byte[] props = SevenZipCraft.AesProps(10, [], [.. Enumerable.Repeat((byte)7, 16)]);
        uint link = 0x8000 | (0xA1FFu << 16), plain = 0x8000 | (0x81A4u << 16);
        byte[] attributes = [0x15, 10, 1, 0, .. BitConverter.GetBytes(plain), .. BitConverter.GetBytes(link)];
        string path = ForeignData.Write(t, "a.7z", SevenZipCraft.Build([SevenZipCraft.Encrypted("pw", props, file, target)], fileProperties: attributes));
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "f0.bin"), "already there");
        int asked = 0;
        using var s = ArchiveSources.Open(path, new ArchiveOpenOptions { Password = () => { asked++; return "not it"; } }, Ct);
        Assert.True(s.Items[1].IsLink);
        Assert.Throws<WrongPasswordException>(() => s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip }, null, Ct));
        Assert.Equal(1, asked);
        Assert.Equal(["f0.bin"], Directory.GetFileSystemEntries(dest).Select(Path.GetFileName));
    }

    [Fact]
    public void ATarHardLinkToASkippedFileCountsTheSecondPassBeforeTheStart()
    {
        // The link's file is already there, so the link is written from a second pass up to that file: twice its
        // size is decoded, which the rule refuses before anything is written.
        using var t = new TempDir();
        const int Size = 4 << 20;
        string path = P(t, "a.tar.gz");
        File.WriteAllBytes(path, ForeignData.GZip([
            .. RawTar.Entry(RawTar.Header("ok.txt", size: 2), Data("ok")),
            .. RawTar.Entry(RawTar.Header("big.bin", size: Size), new byte[Size]),
            .. RawTar.Entry(RawTar.Header("hl", '1', link: "big.bin"), []),
            .. RawTar.End]));
        long length = new FileInfo(path).Length;
        // Room for the file once and a half, not twice.
        var limits = NoReserve with { ExpansionFloorBytes = 1, MaxExpansionRatio = Size * 1.5 / length };
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "big.bin"), "already there");
        using var s = ArchiveSources.Open(path, ct: Ct);
        Assert.Equal(3, s.Items.Count);
        Assert.Throws<ExpansionLimitException>(() => s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip, Limits = limits }, null, Ct));
        Assert.Equal(["big.bin"], Directory.GetFileSystemEntries(dest).Select(Path.GetFileName));
    }

    /// <summary>A .tar.gz of <paramref name="size"/> zeros in big.bin followed by the given hard links (name, target).</summary>
    private static string TarWithLinks(TempDir t, int size, params (string Name, string Target)[] links)
    {
        string path = P(t, "links.tar.gz");
        var tar = new List<byte>(RawTar.Entry(RawTar.Header("big.bin", size: size), new byte[size]));
        foreach (var (name, target) in links) tar.AddRange(RawTar.Entry(RawTar.Header(name, '1', link: target), []));
        tar.AddRange(RawTar.End);
        File.WriteAllBytes(path, ForeignData.GZip([.. tar]));
        return path;
    }

    [Fact]
    public void TestOfATarWithHardLinksCountsOnlyWhatItDecodes()
    {
        // Test reads big.bin once; Extract also copies it for each of the three links, four times in all.
        using var t = new TempDir();
        const int Size = 4 << 20;
        string path = TarWithLinks(t, Size, ("l1", "big.bin"), ("l2", "big.bin"), ("l3", "big.bin"));
        var limits = NoReserve with { ExpansionFloorBytes = 1, MaxExpansionRatio = Size * 2.0 / new FileInfo(path).Length };
        using var s = ArchiveSources.Open(path, new ArchiveOpenOptions { Limits = limits }, Ct);
        var test = s.Test(null, null, Ct);
        Assert.Equal((1, 0), (test.FilesOk, test.FilesFailed));
        string dest = P(t, "out");
        Assert.Throws<ExpansionLimitException>(() => s.Extract(dest, new ArchiveExtractRequest(), null, Ct));
        Assert.False(Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any());
    }

    [Fact]
    public void ChainedTarHardLinksAreCountedBeforeTheStart()
    {
        // l2 names l1, l3 names l2: the extraction copies big.bin for each, four times its size in all.
        using var t = new TempDir();
        const int Size = 4 << 20;
        string path = TarWithLinks(t, Size, ("l1", "big.bin"), ("l2", "l1"), ("l3", "l2"));
        var limits = NoReserve with { ExpansionFloorBytes = 1, MaxExpansionRatio = Size * 2.5 / new FileInfo(path).Length };
        using var s = ArchiveSources.Open(path, ct: Ct);
        string dest = P(t, "out");
        Assert.Throws<ExpansionLimitException>(() => s.Extract(dest, new ArchiveExtractRequest { Limits = limits }, null, Ct));
        Assert.False(Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any());
        // Within the limit, the chain is written as copies.
        var all = s.Extract(dest, new ArchiveExtractRequest { Limits = NoReserve with { ExpansionFloorBytes = 1, MaxExpansionRatio = Size * 4.5 / new FileInfo(path).Length } }, null, Ct);
        Assert.Equal(4, all.FilesOk);
    }

    [Fact]
    public void LinksToAFileLeftInTheArchiveAreCountedAsOneReadAndCopiesBeforeTheStart()
    {
        // Only the links are chosen: the first reads big.bin by one more pass, the next two copy what it wrote, so
        // the extraction decodes big.bin four times in all (once while reading the archive). It is refused before
        // anything is written.
        using var t = new TempDir();
        const int Size = 4 << 20;
        string path = TarWithLinks(t, Size, ("l1", "big.bin"), ("l2", "big.bin"), ("l3", "big.bin"));
        var limits = NoReserve with { ExpansionFloorBytes = 1, MaxExpansionRatio = Size * 2.5 / new FileInfo(path).Length };
        using var s = ArchiveSources.Open(path, ct: Ct);
        string dest = P(t, "out");
        int parts = 0;
        GuardedExtractor.PartNameOverride = target => { parts++; return Extractor.PartName(target); };
        try
        {
            Assert.Throws<ExpansionLimitException>(() => s.Extract(dest, new ArchiveExtractRequest { Indices = new HashSet<int> { 1, 2, 3 }, Limits = limits }, null, Ct));
        }
        finally { GuardedExtractor.PartNameOverride = null; }
        Assert.Equal(0, parts);
        var all = s.Extract(dest, new ArchiveExtractRequest { Indices = new HashSet<int> { 1, 2, 3 }, Limits = NoReserve with { ExpansionFloorBytes = 1, MaxExpansionRatio = Size * 4.5 / new FileInfo(path).Length } }, null, Ct);
        Assert.Equal(3, all.FilesOk);
        foreach (var name in new[] { "l1", "l2", "l3" }) Assert.Equal(Size, new FileInfo(P(t, "out", name)).Length);
    }

    [Fact]
    public void EveryShapeOfTarHardLinksIsCountedBeforeTheStartAsTheExtractionReadsIt()
    {
        // An entry first: a file, or a volume header that carries data, neither chosen; or a chosen file of the same name
        // as the next, with one file of a name allowed, so the next is refused and links copy this one. Then the file the links name (not
        // chosen, chosen, chosen and already there, or chosen but too deep for the extraction's limit, which still
        // reads it for links), named by a PAX record after a volume header. Then up to three hard links, each not
        // chosen, chosen, or chosen and already there, each after the first naming the file or the link before it
        // (chains of up to two links; three links only with Overwrite), and a file after. No size is a multiple of
        // 512. Extracted with Skip or Overwrite (only Skip looks at what is there), and tested. What the check before
        // the start counts must be exactly what the run reads: the listing knows where every entry ends in the
        // stream, so there is no slack.
        using var t = new TempDir();
        const int Size = 2000;
        var unlimited = NoReserve with { AllowLargeExpansion = true };
        var wrong = new List<string>();
        int cases = 0, refusedButRead = 0;
        foreach (var lead in new[] { "file", "volume", "same name" })
            foreach (var target in new[] { "not chosen", "chosen", "there", "refused" })
                for (int n = 0; n <= 3; n++)
                    foreach (var states in Combinations(3, n))
                        foreach (var chain in Combinations(2, Math.Max(0, n - 1)))
                            foreach (var mode in new[] { "Skip", "Overwrite", "Test" })
                            {
                                if (mode != "Skip" && (target == "there" || states.Contains(2))) continue;
                                if (mode != "Overwrite" && n > 2) continue;
                                cases++;
                                string file = target == "refused" ? "d/f" : "f";
                                var tar = new List<byte>(lead != "volume"
                                    ? RawTar.Entry(RawTar.Header(lead == "file" ? "a.bin" : "f", size: 700), [.. Enumerable.Repeat((byte)1, 700)])
                                    : RawTar.Entry(RawTar.Header("volume", 'V', size: 1000), [.. Enumerable.Repeat((byte)2, 1000)]));
                                if (lead == "volume") tar.AddRange(RawTar.Pax(("path", file)));
                                tar.AddRange(RawTar.Entry(RawTar.Header(lead == "volume" ? "other" : file, size: Size), [.. Enumerable.Range(0, Size).Select(i => (byte)i)]));
                                for (int i = 0; i < n; i++)
                                    tar.AddRange(RawTar.Entry(RawTar.Header($"l{i + 1}", '1', link: i > 0 && chain[i - 1] == 1 ? $"l{i}" : file), []));
                                tar.AddRange(RawTar.Entry(RawTar.Header("z.bin", size: 300), new byte[300]));
                                tar.AddRange(RawTar.End);
                                string dir = P(t, cases.ToString(System.Globalization.CultureInfo.InvariantCulture));
                                string dest = Path.Combine(dir, "out");
                                Directory.CreateDirectory(dest);
                                string path = Path.Combine(dir, "a.tar");
                                File.WriteAllBytes(path, [.. tar]);
                                var indices = new HashSet<int> { n + 2 };
                                if (target != "not chosen") indices.Add(1);
                                if (lead == "same name") indices.Add(0);
                                if (target == "there") File.WriteAllText(Path.Combine(dest, "f"), "old");
                                for (int i = 0; i < n; i++)
                                {
                                    if (states[i] != 0) indices.Add(i + 2);
                                    if (states[i] == 2) File.WriteAllText(Path.Combine(dest, $"l{i + 1}"), "old");
                                }
                                var limits = target == "refused" ? unlimited with { MaxPathDepth = 1 } : unlimited;
                                long before = -1, counted = -1;
                                ForeignSource.CountedOverride = (b, c) => (before, counted) = (b, c);
                                if (lead == "same name") GuardedExtractor.MaxCopiesOverride = 1;
                                try
                                {
                                    using var s = ArchiveSources.Open(path, new ArchiveOpenOptions { Limits = unlimited }, Ct);
                                    var res = mode == "Test"
                                        ? s.Test(item => indices.Contains(item.Index), null, Ct)
                                        : s.Extract(dest, new ArchiveExtractRequest
                                        {
                                            Indices = indices, Limits = limits, Overwrite = mode == "Skip" ? OverwriteMode.Skip : OverwriteMode.Overwrite,
                                        }, null, Ct);
                                    Assert.Equal(0, res.FilesFailed);
                                    if (lead == "same name" && target == "chosen" && mode != "Test") Assert.Equal(1, res.SkippedUnsafe);
                                }
                                finally
                                {
                                    ForeignSource.CountedOverride = null;
                                    GuardedExtractor.MaxCopiesOverride = null;
                                }
                                if (target == "refused" && mode != "Test" && counted > tar.Count) refusedButRead++;
                                string shape = $"{mode}, {lead} first, file {target}, links [{string.Join(", ", states.Select((st, i) =>
                                    $"{(st == 0 ? "not chosen" : st == 1 ? "chosen" : "there")} to {(i > 0 && chain[i - 1] == 1 ? $"l{i}" : "the file")}"))}]";
                                if (before != counted) wrong.Add($"{shape}: counted {before} before the start, read {counted}");
                            }
        Assert.InRange(cases, 600, 900);
        // The file refused for its depth is still read by the pass after the main one, for the links that name it.
        Assert.True(refusedButRead > 0);
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {cases} shapes:\n" + string.Join("\n", wrong.Take(40)));
    }

    [Fact]
    public void HardLinksReadAfterTheMainPassTakeTheirNamesWhenTheyAreWritten()
    {
        // At most two entries of one name. A link to a file the extraction does not write is written after the main
        // pass, so its name counts then, after the files and copies of the main pass, in the order of the files they
        // name. Each shape: (name, type, link target, size, chosen); the count before the start must be exact.
        var shapes = new (string Name, char Type, string Link, int Size, bool Chosen)[][]
        {
            // Two links named a wait for x; y is written, and the link to it takes a first: one waiting link is refused.
            [("x", '0', "", 3000, false), ("a", '1', "x", 0, true), ("a", '1', "x", 0, true), ("y", '0', "", 700, true), ("a", '1', "y", 0, true)],
            // Two files named a take the name before the link to x is written: it is refused, and so is its copy.
            [("x", '0', "", 3000, false), ("a", '1', "x", 0, true), ("a", '0', "", 700, true), ("a", '0', "", 900, true), ("a", '1', "x", 0, true)],
            // One file named a, then the first link to x takes the second place: its copy is refused.
            [("x", '0', "", 3000, false), ("a", '1', "x", 0, true), ("a", '0', "", 700, true), ("a", '1', "x", 0, true), ("b", '1', "x", 0, true)],
            // Links to two files waiting, served in the order of the files: the link to w comes first.
            [("w", '0', "", 1000, false), ("x", '0', "", 3000, false), ("a", '1', "x", 0, true), ("a", '1', "w", 0, true), ("a", '1', "x", 0, true), ("a", '1', "w", 0, true)],
        };
        using var t = new TempDir();
        var unlimited = NoReserve with { AllowLargeExpansion = true };
        var wrong = new List<string>();
        int number = 0;
        foreach (var shape in shapes)
            foreach (var mode in new[] { OverwriteMode.Overwrite, OverwriteMode.Skip })
            {
                number++;
                var tar = new List<byte>();
                foreach (var (name, type, link, size, _) in shape)
                    tar.AddRange(RawTar.Entry(RawTar.Header(name, type, size: size, link: link), [.. Enumerable.Repeat((byte)number, size)]));
                tar.AddRange(RawTar.End);
                string dir = P(t, number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "a.tar");
                File.WriteAllBytes(path, [.. tar]);
                long before = -1, counted = -1;
                ForeignSource.CountedOverride = (b, c) => (before, counted) = (b, c);
                GuardedExtractor.MaxCopiesOverride = 2;
                try
                {
                    using var s = ArchiveSources.Open(path, new ArchiveOpenOptions { Limits = unlimited }, Ct);
                    var res = s.Extract(Path.Combine(dir, "out"), new ArchiveExtractRequest
                    {
                        Indices = Enumerable.Range(0, shape.Length).Where(i => shape[i].Chosen).ToHashSet(), Limits = unlimited, Overwrite = mode,
                    }, null, Ct);
                    Assert.Equal(0, res.FilesFailed);
                }
                finally
                {
                    ForeignSource.CountedOverride = null;
                    GuardedExtractor.MaxCopiesOverride = null;
                }
                if (before != counted) wrong.Add($"shape {(number + 1) / 2} with {mode}: counted {before} before the start, read {counted}");
            }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>Every sequence of <paramref name="length"/> values below <paramref name="values"/>.</summary>
    private static IEnumerable<int[]> Combinations(int values, int length)
    {
        int count = (int)Math.Pow(values, length);
        for (int c = 0; c < count; c++)
        {
            var seq = new int[length];
            for (int i = 0, v = c; i < length; i++, v /= values) seq[i] = v % values;
            yield return seq;
        }
    }

    [Fact]
    public void SkippingALinkAlreadyThereCountsNothingForIt()
    {
        // big.bin and its link are both there already: with Skip the extraction only reads the archive through.
        using var t = new TempDir();
        const int Size = 4 << 20;
        string path = TarWithLinks(t, Size, ("l1", "big.bin"));
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(P(t, "out", "big.bin"), "mine");
        File.WriteAllText(P(t, "out", "l1"), "mine too");
        var limits = NoReserve with { ExpansionFloorBytes = 1, MaxExpansionRatio = Size * 1.5 / new FileInfo(path).Length };
        using var s = ArchiveSources.Open(path, ct: Ct);
        var res = s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip, Limits = limits }, null, Ct);
        Assert.Equal((0, 2, 0), (res.FilesOk, res.SkippedExisting, res.FilesFailed));
        Assert.Equal("mine too", File.ReadAllText(P(t, "out", "l1")));
    }

    [Fact]
    public void AnEncryptedZipLinkNeedsNoPassword()
    {
        // A link is never created, so its encrypted bytes are never read: no password is asked or checked.
        using var t = new TempDir();
        var z = new ZipCraft();
        z.Add("plain.txt", Data("plain"));
        var link = z.AddZipCrypto("link", Data("plain.txt"), Data("pw"));
        link.MadeBy = (3 << 8) | 20;
        link.External = 0xA1FFu << 16;
        string path = ForeignData.Write(t, "a.zip", z.Build());
        using var s = ArchiveSources.Open(path, ct: Ct);
        var res = s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct);
        Assert.Equal((1, 1, 0), (res.FilesOk, res.SkippedLinks, res.FilesFailed));
        var test = s.Test(null, null, Ct);
        Assert.Equal((1, 0), (test.FilesOk, test.FilesFailed));
    }

    [Fact]
    public void AnEncryptedSevenZipBlockHoldingOnlyARefusedEntryIsNotRead()
    {
        // A plain block with a file, and an encrypted block whose only entry is a FIFO, which is never extracted: no
        // password is needed, and none is asked in the middle of the run.
        using var t = new TempDir();
        byte[] props = SevenZipCraft.AesProps(10, [], [.. Enumerable.Repeat((byte)7, 16)]);
        uint plain = 0x8000 | (0x81A4u << 16), fifo = 0x8000 | (0x11A4u << 16);
        byte[] attributes = [0x15, 10, 1, 0, .. BitConverter.GetBytes(plain), .. BitConverter.GetBytes(fifo)];
        string path = ForeignData.Write(t, "a.7z", SevenZipCraft.Build(
            [SevenZipCraft.Plain(Data("plain")), SevenZipCraft.Encrypted("pw", props, Data("not a file"))], fileProperties: attributes));
        using var s = ArchiveSources.Open(path, ct: Ct);
        var res = s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct);
        Assert.Equal((1, 1, 0), (res.FilesOk, res.SkippedUnsupported, res.FilesFailed));
        var test = s.Test(null, null, Ct);
        Assert.Equal((1, 0), (test.FilesOk, test.FilesFailed));
    }

    [Fact]
    public void AnEntryNamedAsTheArchiveIsWrittenUnderAFreeNameSoItsPasswordIsChecked()
    {
        // With Skip, a file already there is left out of the checks, but never the archive being read: an entry of its
        // name is written under a free name, so its password is asked and checked first.
        using var t = new TempDir();
        var z = new ZipCraft();
        z.AddAes("a.zip", ForeignData.Text(4000), "pw");
        string zip = ForeignData.Write(t, "a.zip", z.Build());
        int asked = 0;
        using var s = ArchiveSources.Open(zip, new ArchiveOpenOptions { Password = () => { asked++; return "not it"; } }, Ct);
        Assert.Throws<WrongPasswordException>(() => s.Extract(t.Path, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip }, null, Ct));
        Assert.Equal(1, asked);
    }

    /// <summary>An .osa holding ok.txt (stored) and <paramref name="big"/>: 2 MiB of zeros in a zstd block of its own,
    /// far past ten times the archive, which the expansion rule refuses.</summary>
    private static string Expanding(string path, string big)
    {
        var ok = Data("ok");
        var zeros = new byte[2 << 20];
        using var w = new OsaWriter(path, new OsaWriterOptions { SpareThreshold = long.MaxValue });
        var (sd, sp) = PipelineExecutor.Encode(PipelineSpec.Parse("store", MethodRegistry.Default), ok, CodecContext.None);
        int stored = w.WriteBlock(sd, BlockBody.Hash128(ok), sp, ok.Length);
        var (zd, zp) = PipelineExecutor.Encode(PipelineSpec.Parse("zstd(level=3)", MethodRegistry.Default), zeros, CodecContext.None);
        int packed = w.WriteBlock(zd, BlockBody.Hash128(zeros), zp, zeros.Length);
        var entries = new[]
        {
            new ArchiveEntry { Path = "ok.txt", Kind = EntryKind.File, Size = ok.Length, Segments = [new Segment(stored, 0, ok.Length)], Hash = XxHash128.HashToUInt128(ok) },
            new ArchiveEntry { Path = big, Kind = EntryKind.File, Size = zeros.Length, Segments = [new Segment(packed, 0, zeros.Length)], Hash = XxHash128.HashToUInt128(zeros) },
        };
        w.Finish([.. entries.OrderBy(e => e.Path, StringComparer.Ordinal)]);
        w.Commit(overwrite: false);
        return path;
    }

    [Fact]
    public void AnOsaEntryAlreadyThereIsLeftOutOfTheExpansionCheck()
    {
        using var t = new TempDir();
        string archive = Expanding(P(t, "a.osa"), "big.bin");
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "big.bin"), "already there");
        using var s = ArchiveSources.Open(archive, new ArchiveOpenOptions { Limits = Strict }, Ct);
        // Where it would be written, it counts.
        Assert.Throws<ExpansionLimitException>(() => s.Extract(P(t, "all"), new ArchiveExtractRequest(), null, Ct));
        var res = s.Extract(dest, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip }, null, Ct);
        Assert.Equal((1, 1), (res.FilesOk, res.SkippedExisting));
        Assert.Equal("already there", File.ReadAllText(Path.Combine(dest, "big.bin")));
    }

    [Fact]
    public void AnOsaEntryRefusedForALinkOnTheWayIsLeftOutOfTheExpansionCheck()
    {
        using var t = new TempDir();
        string archive = Expanding(P(t, "a.osa"), "link/big.bin");
        string dest = P(t, "out"), elsewhere = P(t, "elsewhere");
        Directory.CreateDirectory(dest);
        Directory.CreateDirectory(elsewhere);
        Assert.SkipUnless(ExtractSafetyTests.TryLink(Path.Combine(dest, "link"), elsewhere), "Making a symbolic link needs a privilege this account does not have.");
        using var s = ArchiveSources.Open(archive, new ArchiveOpenOptions { Limits = Strict }, Ct);
        var res = s.Extract(dest, new ArchiveExtractRequest(), null, Ct);
        Assert.Equal((1, 1), (res.FilesOk, res.SkippedUnsafe));
        Assert.Empty(Directory.GetFiles(elsewhere));
    }

    [Fact]
    public void AnOsaEntryNamedAsTheArchiveOrAsAFileWrittenEarlierIsCounted()
    {
        // With Skip, a file already there is left out of the checks, but never the archive being read nor a file an
        // earlier pass wrote: an entry of either name is written under a free name, so it counts.
        using var t = new TempDir();
        string archive = Expanding(P(t, "a.osa"), "a.osa");
        using (var s = ArchiveSources.Open(archive, new ArchiveOpenOptions { Limits = Strict }, Ct))
            Assert.Throws<ExpansionLimitException>(() => s.Extract(t.Path, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip }, null, Ct));
        using (var s = ArchiveSources.Open(archive, new ArchiveOpenOptions { Limits = Strict with { AllowLargeExpansion = true } }, Ct))
        {
            var res = s.Extract(t.Path, new ArchiveExtractRequest { Overwrite = OverwriteMode.Skip }, null, Ct);
            Assert.Equal((2, 0, 1), (res.FilesOk, res.SkippedExisting, res.Renamed));
        }

        string earlier = Expanding(P(t, "b.osa"), "big.bin");
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "big.bin"), "from an earlier pass");
        using (var s = ArchiveSources.Open(earlier, new ArchiveOpenOptions { Limits = Strict }, Ct))
            Assert.Throws<ExpansionLimitException>(() => s.Extract(dest, new ArchiveExtractRequest
            {
                Overwrite = OverwriteMode.Skip, WrittenEarlier = [Path.Combine(dest, "big.bin")],
            }, null, Ct));
    }

    [Fact]
    public void OsaExtractionKeepsTheReserveWhileWriting()
    {
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), Enumerable.Range(0, 5).Select(i => ($"f{i}.bin", (byte[]?)new byte[1000])), blockSize: 1000);
        using var s = ArchiveSources.Open(archive, new ArchiveOpenOptions { Limits = NoReserve with { FreeSpaceReserveBytes = 1 << 20 } }, Ct);
        int calls = 0;
        GuardedExtractor.FreeSpaceIntervalOverride = 1;
        try
        {
            // Room before the start; then another program fills the drive.
            using var _ = FreeSpace.Simulate(_ => Interlocked.Increment(ref calls) == 1 ? (1L << 30, 1L << 40) : (1000, 1L << 40));
            Assert.Throws<FreeSpaceException>(() => s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct));
        }
        finally
        {
            GuardedExtractor.FreeSpaceIntervalOverride = null;
        }
        Assert.True(calls >= 2);
        Assert.DoesNotContain(FilesUnder(P(t, "out")), f => f.Contains(".osmium-part-", StringComparison.Ordinal));
    }

    [Fact]
    public void TheVolumeIsTheOneThatHoldsTheNearestExistingFolder()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Directory.Exists("/dev/shm"), "Needs a volume mounted in a folder (/dev/shm on Linux).");
        var shm = new DriveInfo("/dev/shm");
        var root = new DriveInfo("/");
        Assert.SkipWhen(shm.TotalSize == root.TotalSize, "/dev/shm is the same size as /.");
        var probe = FreeSpace.Probe(Path.Combine("/dev/shm", "not", "made", "yet"));
        Assert.Equal(shm.TotalSize, probe?.Total);
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("tar")]
    [InlineData("gz")]
    [InlineData("osa")]
    public void TheArchiveIsMeasuredThroughItsOpenHandleNotItsPath(string kind)
    {
        // 2 MiB of zeros take a few KiB: past ten times the archive, which the rule refuses.
        using var t = new TempDir();
        string path = P(t, "archive." + kind);
        var zeros = new byte[2 << 20];
        switch (kind)
        {
            case "zip": File.WriteAllBytes(path, ForeignData.Zip([("big.bin", zeros)])); break;
            case "tar": File.WriteAllBytes(path, ForeignData.GZip(ForeignData.Tar([("big.bin", zeros)]))); path = Rename(path, P(t, "archive.tar.gz")); break;
            case "gz": File.WriteAllBytes(path, ForeignData.GZip(zeros)); break;
            default: Write(path, [("small.txt", Data("small"))]); break;
        }
        long length = new FileInfo(path).Length;
        // Another program moves the archive away as soon as it is open and puts a far larger file in its place.
        void Swap(string opened)
        {
            if (File.Exists(P(t, "moved-away"))) return;
            File.Move(opened, P(t, "moved-away"));
            File.WriteAllBytes(opened, new byte[64 << 20]);
        }
        var limits = NoReserve with { ExpansionFloorBytes = 1 << 20, MaxExpansionRatio = 10 };
        IArchiveSource s;
        ArchiveSources.OpenedOverride = Swap;
        try
        {
            // A TAR is read through when it is opened, so the rule refuses it then.
            if (kind == "tar")
            {
                Assert.Throws<ExpansionLimitException>(() => ArchiveSources.Open(path, new ArchiveOpenOptions { Limits = limits }, Ct));
                Assert.Equal(64L << 20, new FileInfo(path).Length);
                return;
            }
            s = ArchiveSources.Open(path, new ArchiveOpenOptions { Limits = limits }, Ct);
        }
        finally { ArchiveSources.OpenedOverride = null; }
        using (s)
        {
            Assert.Equal(64L << 20, new FileInfo(path).Length);
            Assert.Equal(length, s.FileLength);
            // Measured by the larger file, 2 MiB would pass the rule; by the archive that is open, it does not.
            if (kind != "osa") Assert.Throws<ExpansionLimitException>(() => s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct));
            else Assert.Equal(1, s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct).FilesOk);
        }

        static string Rename(string from, string to)
        {
            File.Move(from, to);
            return to;
        }
    }

    [Fact]
    public void AFolderNotMadeYetIsAskedOfTheNearestFolderThatExists()
    {
        using var t = new TempDir();
        var here = FreeSpace.Probe(t.Path);
        var below = FreeSpace.Probe(P(t, "not", "made", "yet"));
        Assert.NotNull(here);
        Assert.NotNull(below);
        Assert.Equal(here.Value.Total, below.Value.Total);
        Assert.True(below.Value.Free > 0 && below.Value.Free <= below.Value.Total);
        if (OperatingSystem.IsWindows())
        {
            // The drive's own numbers, unless the temporary folder is on a volume mounted in a folder of it.
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(t.Path))!);
            Assert.SkipWhen(drive.TotalSize != here.Value.Total, "The temporary folder is on a volume mounted in a folder.");
            Assert.Equal(drive.TotalSize, below.Value.Total);
        }
    }

    [Fact]
    public void AShareIsAskedOfTheVolumeItIsOn()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "UNC paths are Windows paths.");
        using var t = new TempDir();
        string full = Path.GetFullPath(t.Path);
        string root = Path.GetPathRoot(full)!;
        Assert.SkipUnless(root.Length == 3 && root[1] == ':', "The temporary folder is not on a drive letter.");
        // The administrative share of the drive the temporary folder is on, through this computer's own name.
        string unc = Path.Combine(@"\\localhost\" + root[0] + "$", full[3..]);
        Assert.SkipUnless(Directory.Exists(unc), "The administrative share of the drive cannot be reached here.");
        var local = FreeSpace.Probe(t.Path);
        var share = FreeSpace.Probe(Path.Combine(unc, "not", "made", "yet"));
        Assert.NotNull(share);
        Assert.Equal(local?.Total, share.Value.Total);
    }

    [Fact]
    public void AFileIsListedWithEveryPipelineItsPiecesUse()
    {
        using var t = new TempDir();
        string path = P(t, "two.osa");
        var one = Data("first piece ");
        var two = new byte[4096];
        using (var w = new OsaWriter(path, new OsaWriterOptions { SpareThreshold = long.MaxValue }))
        {
            var (d1, p1) = PipelineExecutor.Encode(PipelineSpec.Parse("store", MethodRegistry.Default), one, CodecContext.None);
            int f1 = w.WriteBlock(d1, BlockBody.Hash128(one), p1, one.Length);
            var (d2, p2) = PipelineExecutor.Encode(PipelineSpec.Parse("zstd(level=3)", MethodRegistry.Default), two, CodecContext.None);
            int f2 = w.WriteBlock(d2, BlockBody.Hash128(two), p2, two.Length);
            w.Finish([new ArchiveEntry
            {
                Path = "f.bin", Kind = EntryKind.File, Size = one.Length + two.Length, Hash = XxHash128.HashToUInt128([.. one, .. two]),
                Segments = [new Segment(f1, 0, one.Length), new Segment(f2, 0, two.Length)],
            }], ct: TestContext.Current.CancellationToken);
            w.Commit(overwrite: false);
        }
        using var s = ArchiveSources.Open(path, ct: Ct);
        Assert.StartsWith("store, zstd(", s.Items.Single().Method);
    }

    [Fact]
    public void AHeaderWhoseExtensionRunsPastTheEndSaysSoInOsmiumsWords()
    {
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("f.txt", Data("f"))]);
        var bytes = File.ReadAllBytes(archive);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32), 500_000);
        File.WriteAllBytes(archive, bytes);
        var e = Assert.ThrowsAny<CorruptDataException>(() => OsaReader.Open(archive).Dispose());
        Assert.StartsWith("Unexpected end of archive", e.Message);
    }

    [Fact]
    public void ADamagedIndexFrameHeaderIsCalledTheIndex()
    {
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("f.txt", Data("f"))]);
        var bytes = File.ReadAllBytes(archive);
        int index = bytes.AsSpan().LastIndexOf(Osa.FrameMagic);
        bytes[index + 9] ^= 0x40; // in its frame number, covered by the header CRC
        File.WriteAllBytes(archive, bytes);
        var e = Assert.ThrowsAny<CorruptDataException>(() => OsaReader.Open(archive).Dispose());
        Assert.DoesNotContain("18446744073709551615", e.Message);
        Assert.Contains("index", e.Message);
    }
}
