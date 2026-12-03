using System.IO.Hashing;
using Osmium.Core.Container;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests;

/// <summary>Salvage does bounded work on crafted input, and never calls a damaged archive intact.</summary>
public sealed class SalvageLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly MethodRegistry Reg = MethodRegistry.Default;

    /// <summary>An archive of the files given, each in a block of its own made with <paramref name="pipeline"/>.</summary>
    internal static string Write(string path, IEnumerable<(string Name, byte[] Data)> files, string pipeline = "store", OsaWriterOptions? options = null)
    {
        using var w = new OsaWriter(path, options);
        var entries = new List<ArchiveEntry>();
        foreach (var (name, data) in files)
        {
            var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse(pipeline, Reg), data, CodecContext.None);
            int frame = w.WriteBlock(desc, BlockBody.Hash128(data), payload, data.Length);
            entries.Add(new ArchiveEntry
            {
                Path = name, Kind = EntryKind.File, Size = data.Length, Segments = data.Length == 0 ? [] : [new Segment(frame, 0, data.Length)],
                Hash = XxHash128.HashToUInt128(data),
            });
        }
        w.Finish(entries);
        w.Commit(overwrite: true);
        return path;
    }

    /// <summary>The archive's bytes with <paramref name="inserted"/> put just before its index frame (the footer still
    /// ends the file and checks out).</summary>
    private static string InsertBeforeIndex(string archive, string path, IEnumerable<byte[]> inserted)
    {
        var b = File.ReadAllBytes(archive);
        long indexOffset = BitConverter.ToInt64(b, b.Length - 32);
        File.WriteAllBytes(path, [.. b[..(int)indexOffset], .. inserted.SelectMany(x => x), .. b[(int)indexOffset..]]);
        return path;
    }

    private static byte[] IndexFrameOf(string archive)
    {
        var b = File.ReadAllBytes(archive);
        long offset = BitConverter.ToInt64(b, b.Length - 32), length = BitConverter.ToInt64(b, b.Length - 24);
        return b[(int)offset..(int)(offset + length)];
    }

    [Fact]
    public void CopiesOfOneIndexFrameAreDecodedOnce()
    {
        using var t = new TempDir();
        string archive = Write(t.Sub("a.osa"), [("a.txt", "alpha"u8.ToArray()), ("b.txt", "beta"u8.ToArray())]);
        var index = IndexFrameOf(archive);
        string crafted = InsertBeforeIndex(archive, t.Sub("copies.osa"), Enumerable.Repeat(index, 200));
        int decodes = 0;
        var res = Salvage.Run(crafted, t.Sub("out"), null, new SalvageOptions { OnIndexDecode = _ => Interlocked.Increment(ref decodes) }, Ct);
        Assert.Equal(1, decodes);
        Assert.Equal(2, res.FilesRecovered);
        Assert.Equal(200, res.Frames.Count(f => f.IsIndex && f.State == SalvageFrameState.Duplicate));
    }

    [Fact]
    public void OnlySoManyDifferentIndexFramesAreDecodedAndTheReportSaysSo()
    {
        using var t = new TempDir();
        string archive = Write(t.Sub("a.osa"), [("a.txt", "alpha"u8.ToArray()), ("b.txt", "beta"u8.ToArray())]);
        // Index frames of other archives, each different, between this archive's blocks and its index.
        var others = Enumerable.Range(0, 40).Select(i => IndexFrameOf(Write(t.Sub($"o{i}.osa"), [($"other-{i}.txt", new byte[10 + i])]))).ToList();
        string crafted = InsertBeforeIndex(archive, t.Sub("many.osa"), others);
        int decodes = 0;
        var res = Salvage.Run(crafted, t.Sub("out"), null, new SalvageOptions { OnIndexDecode = _ => Interlocked.Increment(ref decodes) }, Ct);
        Assert.InRange(decodes, 1, 17);
        Assert.Equal(2, res.FilesRecovered); // the file list at the end is always decoded first
        Assert.Contains(res.Notes, n => n.Contains("different file lists"));
        Assert.Contains(res.Frames, f => f.IsIndex && f.Problem?.Contains("not checked") == true);
    }

    [Fact]
    public void WithItsFileListASmallArchiveCannotWriteFarMoreThanItsSize()
    {
        using var t = new TempDir();
        // 16 MiB of zeros compress to a few hundred bytes: what would be written is thousands of times the archive.
        string archive = Write(t.Sub("zeros.osa"), [("zeros.bin", new byte[16 << 20]), ("note.txt", "a note"u8.ToArray())], "zstd(level=3)");
        string dest = t.Sub("out");
        var res = Salvage.Run(archive, dest, null, new SalvageOptions { MaxExpansion = 200 }, Ct);
        Assert.NotNull(res.Refused);
        Assert.Contains("the size of the archive", res.Refused);
        Assert.False(Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any());
        Assert.Equal(1, res.ExitCode);
        // Without the limit everything comes back.
        Assert.Equal(0, Salvage.Run(archive, dest, null, null, Ct).ExitCode);
        Assert.Equal(16 << 20, new FileInfo(Path.Combine(dest, "zeros.bin")).Length);
    }
}
