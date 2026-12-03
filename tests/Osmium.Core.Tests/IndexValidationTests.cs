using Osmium.Core.Container;
using Osmium.Core.IO;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests;

/// <summary>
/// A damaged or crafted index is reported as corrupt data, never as an out-of-range crash, and a segment can never
/// point outside its block, whatever offsets and lengths the index holds.
/// </summary>
public class IndexValidationTests
{
    private static readonly MethodRegistry Reg = MethodRegistry.Default;

    private static ArchiveIndex Index(int blocks, params Segment[] segments)
    {
        var idx = new ArchiveIndex();
        for (int i = 0; i < blocks; i++)
            idx.Blocks.Add(new BlockInfo(i, 0, Osa.FrameHeaderSize + 10, 100, 0, new BlockDescriptor(PipelineSpec.Parse("store", Reg), [100])));
        idx.Entries.Add(new ArchiveEntry
        {
            Path = "a.txt", Kind = EntryKind.File, Size = segments.Sum(s => s.Length), Segments = segments,
        });
        return idx;
    }

    private static Exception Read(ArchiveIndex idx) =>
        Assert.ThrowsAny<IOException>(() => ArchiveIndex.Deserialize(idx.Serialize(), 0, Reg));

    [Fact]
    public void ValidIndexReadsBack()
    {
        var idx = ArchiveIndex.Deserialize(Index(1, new Segment(0, 0, 60), new Segment(0, 60, 40)).Serialize(), 0, Reg);
        Assert.Equal(100, idx.Entries.Single().Size);
    }

    [Fact]
    public void FileInAnArchiveWithoutBlocksIsCorrupt()
    {
        var e = Read(Index(0, new Segment(0, 0, 10)));
        Assert.IsType<CorruptDataException>(e);
    }

    [Fact]
    public void SegmentInAMissingBlockIsRejected()
    {
        // Block 1 of a one-block archive: rejected by the reader's bounds check (an InvalidDataException).
        Assert.ThrowsAny<Exception>(() => ArchiveIndex.Deserialize(Index(1, new Segment(1, 0, 10)).Serialize(), 0, Reg));
    }

    [Theory]
    [InlineData(-10L, 20L)]             // a negative offset, stored as a huge unsigned value
    [InlineData(50L, long.MaxValue)]    // offset + length overflows
    [InlineData(101L, 1L)]              // starts after the block
    [InlineData(90L, 11L)]              // ends after the block
    [InlineData(0L, 0L)]                // empty segment
    public void SegmentOutsideItsBlockIsCorrupt(long offset, long length)
    {
        var e = Read(Index(1, new Segment(0, offset, length)));
        Assert.IsType<CorruptDataException>(e);
        Assert.Contains("outside its block", e.Message);
    }

    [Theory]
    [InlineData("b", "a")]  // out of order
    [InlineData("a", "a")]  // the same path twice, in bytes
    [InlineData("ab", "a")] // a path before its own prefix
    public void PathsThatAreNotInOrderAreCorrupt(string first, string second)
    {
        var idx = new ArchiveIndex();
        idx.Entries.Add(new ArchiveEntry { Path = "x", Kind = EntryKind.Directory });
        idx.Entries.Add(new ArchiveEntry { Path = "yy", Kind = EntryKind.Directory });
        var raw = idx.Serialize();
        // Each record: length, shared prefix (0), suffix length, the suffix. Swap in paths in the order a writer never uses.
        int x = Array.IndexOf(raw, (byte)'x'), y = Array.IndexOf(raw, (byte)'y');
        Assert.Equal(1, raw[x - 1]);
        Assert.Equal(2, raw[y - 1]);
        var crafted = raw[..(x - 3)]
            .Concat(Record(first)).Concat(raw[(x + 3)..(y - 3)]).Concat(Record(second)).Concat(raw[(y + 4)..]).ToArray();
        var e = Assert.ThrowsAny<IOException>(() => ArchiveIndex.Deserialize(crafted, 0, Reg));
        Assert.IsType<CorruptDataException>(e);

        static byte[] Record(string path) => [(byte)(path.Length + 4), 0, (byte)path.Length, .. System.Text.Encoding.UTF8.GetBytes(path), 1, 0];
    }

    [Fact]
    public void BlocksWhoseOffsetsAddUpPastAnyFileAreCorrupt()
    {
        // Each frame length is within the reader's bound, but 4,097 of them add up past 2^63 and would wrap around.
        var idx = new ArchiveIndex();
        for (int i = 0; i < 4097; i++)
            idx.Blocks.Add(new BlockInfo(i, 0, (long.MaxValue >> 12) - 1, 100, 0, new BlockDescriptor(PipelineSpec.Parse("store", Reg), [100])));
        var e = Read(idx);
        Assert.IsType<CorruptDataException>(e);
    }

    [Theory]
    [InlineData(long.MaxValue, 10L)] // offset + length wraps around
    [InlineData(-5L, 10L)]           // a negative offset
    [InlineData(0L, -1L)]            // a negative length
    public void TheWriterRefusesASegmentOutsideItsBlock(long offset, long length)
    {
        using var t = new TempDir();
        using var w = new OsaWriter(t.Sub("a.osa"));
        var data = new byte[100];
        var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse("store", Reg), data, CodecContext.None);
        int frame = w.WriteBlock(desc, BlockBody.Hash128(data), payload, data.Length);
        var e = Assert.Throws<InvalidOperationException>(() => w.Finish([new ArchiveEntry
        {
            Path = "a.txt", Kind = EntryKind.File, Size = length, Segments = [new Segment(frame, offset, length)],
        }], ct: TestContext.Current.CancellationToken));
        Assert.Contains("invalid block region", e.Message);
    }

    [Fact]
    public void BlockWithWrappedRawSizeIsCorrupt()
    {
        // A raw size of 2^64-1 reads back as -1; it must not make every segment look in range.
        var idx = new ArchiveIndex();
        idx.Blocks.Add(new BlockInfo(0, 0, Osa.FrameHeaderSize + 10, -1, 0, new BlockDescriptor(PipelineSpec.Parse("store", Reg), [100])));
        idx.Entries.Add(new ArchiveEntry
        {
            Path = "a.txt", Kind = EntryKind.File, Size = long.MinValue + 100,
            Segments = [new Segment(0, 0, long.MinValue), new Segment(0, 0, 100)],
        });
        var e = Assert.ThrowsAny<IOException>(() => ArchiveIndex.Deserialize(idx.Serialize(), 0, Reg));
        Assert.IsType<CorruptDataException>(e);
    }

    [Fact]
    public void IntWithNegativeLimitAllowsNoValue()
    {
        Assert.Throws<InvalidDataException>(() => new BlobReader(new BlobWriter().U(0).ToArray()).Int(-1));
        Assert.Equal(0, new BlobReader(new BlobWriter().U(0).ToArray()).Int(0));
    }
}

public class ExtractResultWordingTests
{
    [Fact]
    public void OtherErrorsAreNotNewerVersionErrors()
    {
        var newer = "This archive needs a newer version of Osmium: block 3 uses method id 99.";
        Assert.True(new ExtractResult(0, 1, 0, [newer]) { NewerVersionErrors = 1 }.OnlyNewerVersionErrors());
        Assert.False(new ExtractResult(0, 1, 0, [newer, "sub: Access denied"]) { NewerVersionErrors = 1 }.OnlyNewerVersionErrors());
    }
}
