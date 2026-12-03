using Osmium.Core.Container;

namespace Osmium.Core.Tests;

/// <summary>Writing an .osa never fails at the end over its name, a file time or the file list.</summary>
public sealed class OsaWriterEndTests
{
    [Fact]
    public void ATemporaryNameFitsWhenTheArchiveNameHas250Characters()
    {
        using var t = new TempDir();
        string path = t.Sub(new string('z', 246) + ".osa");
        var files = SpareArchives.Files(2, 1000);
        SpareArchives.Write(path, files);
        using (var r = OsaReader.Open(path)) Assert.Equal(files.Count + 1, r.Entries.Count);
        Assert.Equal([Path.GetFullPath(path)], Directory.GetFiles(t.Path).Select(Path.GetFullPath));
    }

    [Fact]
    public void AShortenedTemporaryNameStillMatchesTheDefaultExclude()
    {
        using var t = new TempDir();
        string dir = t.Sub("out");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "keep.txt"), "x");
        using var w = new OsaWriter(Path.Combine(dir, new string('z', 250) + ".osa"));
        Assert.True(File.Exists(w.TempPath));
        Assert.True(Path.GetFileName(w.TempPath).Length <= 255);
        // Another job packing the same folder meanwhile leaves the half-written archive out.
        var scan = Osmium.Core.Planning.Scanner.Scan([dir], new Osmium.Core.Planning.ScanOptions { Excludes = ["*.osa.partial-*"] },
            TestContext.Current.CancellationToken);
        Assert.Equal(["out/keep.txt"], scan.Files.Select(f => f.RelPath));
    }

    private static readonly DateTime Earliest = new(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AFileTimeBefore1601IsStoredAs1601()
    {
        using var t = new TempDir();
        string path = t.Sub("old.osa");
        var old = new DateTime(1500, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        using (var w = new OsaWriter(path))
        {
            w.Finish([
                new ArchiveEntry { Path = "a", Kind = EntryKind.Directory, ModifiedUtc = old, CreatedUtc = old },
                new ArchiveEntry { Path = "b", Kind = EntryKind.Directory, ModifiedUtc = DateTime.MaxValue },
            ], ct: TestContext.Current.CancellationToken);
            w.Commit(overwrite: false);
        }
        using var r = OsaReader.Open(path);
        Assert.Equal(Earliest, r.Entries[0].ModifiedUtc);
        Assert.Equal(Earliest, r.Entries[0].CreatedUtc);
        Assert.Equal(DateTime.MaxValue.Ticks, r.Entries[1].ModifiedUtc!.Value.Ticks);
    }

    [Fact]
    public async Task ABuildStoresAFileTimeBefore1601As1601AndNamesTheFile()
    {
        using var t = new TempDir();
        string input = t.Sub("in");
        Directory.CreateDirectory(Path.Combine(input, "ancient"));
        File.WriteAllText(Path.Combine(input, "ancient", "a.txt"), "from long ago");
        // NTFS cannot keep a time before 1601 and most other disks cannot either, so the scan is given one.
        var scanned = Planning.Scanner.Scan([input], ct: TestContext.Current.CancellationToken);
        var old = new DateTime(1500, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var scan = scanned with { Dirs = [.. scanned.Dirs.Select(d => d.RelPath.EndsWith("ancient") ? d with { ModifiedUtc = old } : d)] };
        var plan = await new Planning.Planner(new Planning.PlanOptions { Profile = Planning.Profile.ByName("fast"), MemoryBudget = 1L << 30 })
            .BuildAsync(scan, TestContext.Current.CancellationToken);
        var r = await Planning.ArchiveBuilder.BuildAsync(plan, new Planning.BuildOptions { OutputPath = t.Sub("a.osa"), MemoryBudget = 1L << 30 },
            TestContext.Current.CancellationToken);
        Assert.Contains(r.Warnings, w => w.Contains("ancient") && w.Contains("1601"));
        using var reader = OsaReader.Open(r.Path);
        Assert.Equal(Earliest, reader.Entries.Single(e => e.Name == "ancient").ModifiedUtc);
    }

    [Fact]
    public async Task CancellingWhileFinishIsPausedStopsItAndLeavesNothing()
    {
        using var t = new TempDir();
        string path = t.Sub("a.osa");
        var gate = new Pipeline.PauseGate();
        using var cts = new CancellationTokenSource();
        var w = new OsaWriter(path);
        string temp = w.TempPath;
        try
        {
            gate.Pause();
            var finishing = Task.Run(() => w.Finish([new ArchiveEntry { Path = "a", Kind = EntryKind.Directory }], ct: cts.Token, gate: gate),
                TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(finishing.IsCompleted, "Finish should wait while the job is paused");
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finishing);
            Assert.Throws<InvalidOperationException>(() => w.Finish([], ct: TestContext.Current.CancellationToken));
        }
        finally { w.Dispose(); }
        Assert.False(File.Exists(temp));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void TheFileListIsCompressedOnceWhetherOrNotItGetsSpareCopies()
    {
        using var t = new TempDir();
        foreach (var (name, files) in new[] { ("few", SpareArchives.Files(2, 100_000)), ("many", SpareArchives.Files(300, 100)) })
        {
            int encodes = -1;
            string path = SpareArchives.Write(t.Sub(name + ".osa"), files, new OsaWriterOptions { SpareThreshold = 0 },
                beforeCommit: w => encodes = w.IndexEncodes);
            Assert.Equal(1, encodes);
            Assert.Equal(name == "few", SpareArchives.TailOf(path).Trailer is not null);
        }
    }

    [Fact]
    public void TheSpareCopyRuleCountsOneIndexFrameHoldingTheFileListUncompressed()
    {
        using var t = new TempDir();
        var files = SpareArchives.Files(2, 200_000);
        // Metadata of zeros: the file list compresses to far under 2 % of the blocks, but is over 2 % of them uncompressed.
        var bulky = new Dictionary<string, byte[]> { ["profile"] = "fast"u8.ToArray(), ["notes"] = new byte[50_000] };
        string with = SpareArchives.Write(t.Sub("with.osa"), files, new OsaWriterOptions { SpareThreshold = 0 });
        string without = SpareArchives.Write(t.Sub("without.osa"), files, new OsaWriterOptions { SpareThreshold = 0 }, bulky);
        foreach (var (path, expected) in new[] { (with, true), (without, false) })
        {
            var tail = SpareArchives.TailOf(path);
            using var r = OsaReader.Open(path);
            long blockFrames = r.Blocks.Sum(b => b.FrameLength);
            Assert.True(tail.IndexLength * SpareCopies.MaxIndexShare <= blockFrames, "the index frame itself is small");
            long estimate = SpareCopies.IndexFrameEstimate(r.Index.Serialize().Length + (expected ? 0 : 16), encrypted: false, padded: false);
            Assert.Equal(expected, estimate * SpareCopies.MaxIndexShare <= blockFrames);
            Assert.Equal(expected, tail.Trailer is not null);
        }
    }

    [Fact]
    public void TwoEntriesWrittenAsTheSamePathAreRefusedBeforeTheArchiveIsMade()
    {
        using var t = new TempDir();
        string path = t.Sub("same.osa");
        // Half of a surrogate pair is written as U+FFFD: the two names would read back as one, twice.
        using (var w = new OsaWriter(path))
        {
            var ex = Assert.Throws<InvalidOperationException>(() => w.Finish([
                new ArchiveEntry { Path = "x\uD800", Kind = EntryKind.Directory },
                new ArchiveEntry { Path = "x\uDC00", Kind = EntryKind.Directory },
            ], ct: TestContext.Current.CancellationToken));
            Assert.Contains("x<U+D800>", ex.Message);
            Assert.Contains("x<U+DC00>", ex.Message);
        }
        Assert.Empty(Directory.GetFiles(t.Path));
    }

    [Fact]
    public void PathsCompareAsTheirUtf8BytesWithoutAllocating()
    {
        string[] paths =
        [
            "", "a", "a/b", "a b", "a/", "ab", "A", "é", "e\u0301", "\uFFFF", "\uE000", "\uD83D\uDE00", "\U0001F600x",
            "\uD800", "\uDC00", "\uD800x", "\uFFFD", "a\uD800", "a\uDBFF\uDFFF", "\u007F", "\u0080", "\u07FF", "\u0800",
        ];
        foreach (var a in paths)
            foreach (var b in paths)
                Assert.Equal(Math.Sign(System.Text.Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(System.Text.Encoding.UTF8.GetBytes(b))),
                    Math.Sign(ArchiveIndex.ComparePaths(a, b)));
        string x = "folder/sub/" + new string('n', 200) + "1", y = "folder/sub/" + new string('n', 200) + "2";
        ArchiveIndex.ComparePaths(x, y);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) ArchiveIndex.ComparePaths(x, y);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}

