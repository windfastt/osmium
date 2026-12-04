using System.Buffers.Binary;
using Osmium.Core.Container;

namespace Osmium.Core.Tests;

/// <summary>Which frames salvage counts as intact and as this archive's.</summary>
public sealed class SalvageOwnershipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void AFrameWhoseDescriptorDoesNotParseIsDamagedNotIntact()
    {
        using var t = new TempDir();
        string archive = SalvageLimitTests.Write(t.Sub("a.osa"), [("a.bin", new byte[3000]), ("b.bin", new byte[4000])]);
        long block0;
        using (var r = OsaReader.Open(archive)) block0 = r.Blocks[0].Offset;
        var b = File.ReadAllBytes(archive);
        // The body prefix: descriptor (length, then stage count first), raw hash, payload hash, payload length, CRC. A
        // stage count of 9 is more than a pipeline may have; the prefix CRC is made to match again.
        int body = (int)block0 + Osa.FrameHeaderSize, descLength = b[body];
        b[body + 1] = 9;
        int at = body + 1 + descLength + 16 + 8;
        while ((b[at] & 0x80) != 0) at++;
        int prefixLength = at + 1 - body;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(body + prefixLength), Osa.Crc(b.AsSpan(body, prefixLength)));
        File.WriteAllBytes(t.Sub("bad.osa"), b);

        var res = Salvage.Run(t.Sub("bad.osa"), t.Sub("out"), null, null, Ct);
        var frame = Assert.Single(res.Frames, f => f.Offset == block0);
        Assert.Equal(SalvageFrameState.Damaged, frame.State);
        Assert.Contains("descriptor", frame.Problem);
        Assert.Contains(res.UnrecognizedRanges, r => r.Start <= block0 && r.End > block0); // not counted as intact bytes
        Assert.Equal(["b.bin"], res.Written);
        Assert.Equal(2, res.ExitCode);
    }

    [Fact]
    public void AnotherArchivesFileListDoesNotTakeTheFramesThisArchivesPlaces()
    {
        using var t = new TempDir();
        var a = new byte[3000];
        var b = new byte[4000];
        new Random(3).NextBytes(a);
        new Random(4).NextBytes(b);
        string archive = SalvageLimitTests.Write(t.Sub("x.osa"), [("a.bin", a), ("b.bin", b)]);
        // Another archive of the same blocks under other names: its file list lists this archive's blocks too.
        string other = SalvageLimitTests.Write(t.Sub("y.osa"), [("other-a.bin", a), ("other-b.bin", b)]);
        var y = File.ReadAllBytes(other);
        long yIndex = BinaryPrimitives.ReadInt64LittleEndian(y.AsSpan(y.Length - 32)), yLength = BinaryPrimitives.ReadInt64LittleEndian(y.AsSpan(y.Length - 24));
        var x = File.ReadAllBytes(archive);
        long xIndex = BinaryPrimitives.ReadInt64LittleEndian(x.AsSpan(x.Length - 32));
        // [header] [blocks] [y's index frame and footer] [x's index frame and footer]
        File.WriteAllBytes(t.Sub("both.osa"), [.. x[..(int)xIndex], .. y[(int)yIndex..(int)(yIndex + yLength + 32)], .. x[(int)xIndex..]]);

        var res = Salvage.Run(t.Sub("both.osa"), t.Sub("out"), null, null, Ct);
        Assert.Equal(2, res.FilesRecovered);
        Assert.All(res.Frames.Where(f => !f.IsIndex), f => Assert.Null(f.ForeignIndexOffset));
        Assert.Equal(xIndex + yLength + 32, res.IndexFrame!.Offset);
    }

    [Fact]
    public void AHeaderCopyWithMorePaddingIsFoundBesideTheSpareFileList()
    {
        using var t = new TempDir();
        var files = SpareArchives.Files(3, 2500);
        string path = SpareArchives.Write(t.Sub("a.osa"), files, new OsaWriterOptions { SpareCopies = SpareCopyPolicy.Always });
        string padded = SpareCopyTests.WithMorePadding(path, t.Sub("padded.osa"), 8192);
        var tail = SpareArchives.TailOf(padded);
        // The file list at the end is damaged: the header copy is found only beside its spare copy, before it.
        string bad = SpareArchives.Damage(padded, t.Sub("bad.osa"), b => b[tail.IndexOffset + 40] ^= 1);

        var res = Salvage.Run(bad, t.Sub("out"), null, null, Ct);
        Assert.Equal(files.Count, res.FilesRecovered);
        long h = tail.HeaderCopyOffset;
        Assert.DoesNotContain(res.UnrecognizedRanges, r => r.Start < h + tail.Trailer!.Value.CopyLength && r.End > h);
    }
}
