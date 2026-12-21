using Osmium.Core.Archives;
using Osmium.Core.Container;
using static Osmium.Core.Tests.ExtractSafetyTests;

namespace Osmium.Core.Tests;

/// <summary>
/// The Mark-of-the-Web reaches every extracted file: read once when the archive is opened, the Internet zone with a
/// warning when the archive's mark cannot be read, never more than a few KiB copied, and on a kept broken file too.
/// </summary>
public class ZoneMarkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string P(TempDir t, params string[] parts) => Path.Combine([t.Path, .. parts]);

    private const string Downloaded = "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/a.osa\r\n";

    private static ZoneMark Read(Func<Stream> open) => Extractor.ReadZone("unused", open);

    [Fact]
    public void AMarkThatCannotBeReadGivesTheInternetZoneAndAWarning()
    {
        var mark = Read(() => throw new IOException("The process cannot access the file because it is being used by another process."));
        Assert.Equal(Extractor.InternetZone, mark.Text);
        Assert.Contains("could not be read", mark.Warning);
        mark = Read(() => throw new UnauthorizedAccessException("Access is denied."));
        Assert.Equal(Extractor.InternetZone, mark.Text);
        Assert.NotNull(mark.Warning);
    }

    [Fact]
    public void NoStreamMeansNoMark()
    {
        Assert.Equal(default, Read(() => throw new FileNotFoundException()));
        Assert.Equal(default, Read(() => throw new NotSupportedException()));
    }

    [Fact]
    public void AnOversizedOrUnreadableMarkBecomesTheInternetZone()
    {
        var huge = Read(() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Downloaded + new string('x', 1 << 20))));
        Assert.Equal(new ZoneMark(Extractor.InternetZone, null), huge);
        Assert.Equal(new ZoneMark(Extractor.InternetZone, null), Read(() => new MemoryStream("not a zone at all"u8.ToArray())));
        Assert.Equal(new ZoneMark(Downloaded, null), Read(() => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Downloaded))));
    }

    [Fact]
    public void AKeptBrokenFileGetsTheMarkToo()
    {
        using var t = new TempDir();
        // The block is intact; the file's own hash does not match what it holds, so it fails verification when complete.
        string archive = P(t, "a.osa");
        var data = Data("MZ chosen bytes");
        using (var w = new OsaWriter(archive, new OsaWriterOptions { SpareThreshold = long.MaxValue }))
        {
            var (desc, payload) = Osmium.Core.Pipeline.PipelineExecutor.Encode(
                Osmium.Core.Pipeline.PipelineSpec.Parse("store", Osmium.Core.Pipeline.MethodRegistry.Default), data, Osmium.Core.Pipeline.CodecContext.None);
            int frame = w.WriteBlock(desc, BlockBody.Hash128(data), payload, data.Length);
            w.Finish([new ArchiveEntry { Path = "payload.exe", Kind = EntryKind.File, Size = data.Length, Segments = [new Segment(frame, 0, data.Length)], Hash = 42 }], ct: TestContext.Current.CancellationToken);
            w.Commit(overwrite: false);
        }
        var marked = new List<string>();
        using var r = OsaReader.Open(archive);
        var res = Extractor.Extract(r, P(t, "out"), null, new ExtractOptions
        {
            KeepBroken = true,
            Zone = Downloaded,
            ZoneWriter = (path, _) => { lock (marked) marked.Add(path); return null; },
        }, null, Ct);
        Assert.Equal(1, res.FilesFailed);
        string kept = Assert.Single(Directory.GetFiles(P(t, "out"), "payload.exe.osmium-part-*"));
        Assert.Equal([kept], marked);
    }

    // ------------------------------------------------------------------ on NTFS

    private static void SkipUnlessStreams() =>
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs NTFS alternate data streams (Windows).");

    [Fact]
    public void ALockedMarkGivesEveryFileTheInternetZoneAndAWarning()
    {
        SkipUnlessStreams();
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("a.txt", Data("a")), ("b.txt", Data("b"))]);
        File.WriteAllText(archive + ":Zone.Identifier", Downloaded);
        using (new FileStream(archive + ":Zone.Identifier", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var s = ArchiveSources.Open(archive, ct: Ct);
            var res = s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct);
            Assert.Equal(2, res.FilesOk);
            Assert.Contains(res.Warnings, w => w.Contains("could not be read", StringComparison.Ordinal));
        }
        foreach (var f in new[] { "a.txt", "b.txt" })
            Assert.Equal(Extractor.InternetZone, File.ReadAllText(P(t, "out", f) + ":Zone.Identifier"));
    }

    [Fact]
    public void ARenamedOpenArchiveKeepsItsMark()
    {
        SkipUnlessStreams();
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("a.txt", Data("a"))]);
        File.WriteAllText(archive + ":Zone.Identifier", Downloaded);
        using var s = ArchiveSources.Open(archive, ct: Ct);
        File.Move(archive, P(t, "moved.osa"));
        Assert.Equal(1, s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct).FilesOk);
        Assert.Equal(Downloaded, File.ReadAllText(P(t, "out", "a.txt") + ":Zone.Identifier"));
    }

    [Fact]
    public void AMebibyteMarkIsNotCopiedOntoEveryFile()
    {
        SkipUnlessStreams();
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("a.txt", Data("a")), ("b.txt", Data("b")), ("c.txt", Data("c"))]);
        File.WriteAllText(archive + ":Zone.Identifier", Downloaded + new string('x', 1 << 20));
        using var s = ArchiveSources.Open(archive, ct: Ct);
        Assert.Equal(3, s.Extract(P(t, "out"), new ArchiveExtractRequest(), null, Ct).FilesOk);
        foreach (var f in new[] { "a.txt", "b.txt", "c.txt" })
            Assert.Equal(Extractor.InternetZone, File.ReadAllText(P(t, "out", f) + ":Zone.Identifier"));
    }
}
