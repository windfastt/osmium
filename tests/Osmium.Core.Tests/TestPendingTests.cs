using System.IO.Hashing;
using Osmium.Core.Container;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests;

/// <summary>Test hashes a file's pieces in file order; the pieces that arrive early are held within a bound.</summary>
public sealed class TestPendingTests
{
    private const int BlockSize = 64 << 10;

    /// <summary>One file whose four pieces lie in blocks 3, 2, 1 and 0, in that order: decoded in block order, every
    /// piece but the last arrives before the one it follows.</summary>
    private static (string Path, byte[] Content) Backwards(TempDir t, bool damageBlock1 = false)
    {
        string path = t.Sub("backwards.osa");
        var rnd = new Random(7);
        var blocks = Enumerable.Range(0, 4).Select(_ => { var b = new byte[BlockSize]; rnd.NextBytes(b); return b; }).ToList();
        using (var w = new OsaWriter(path))
        {
            foreach (var b in blocks)
            {
                var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse("store", MethodRegistry.Default), b, CodecContext.None);
                w.WriteBlock(desc, BlockBody.Hash128(b), payload, b.Length);
            }
            var content = blocks[3].Concat(blocks[2]).Concat(blocks[1]).Concat(blocks[0]).ToArray();
            w.Finish([new ArchiveEntry
            {
                Path = "f.bin", Kind = EntryKind.File, Size = content.Length, Hash = XxHash128.HashToUInt128(content),
                Segments = [.. Enumerable.Range(0, 4).Select(i => new Segment(3 - i, 0, BlockSize))],
            }]);
            w.Commit(overwrite: false);
            if (!damageBlock1) return (path, content);
        }
        // A byte of block 1's payload: its frame no longer verifies.
        long at;
        using (var r = OsaReader.Open(path)) at = r.Blocks[1].Offset + r.Blocks[1].FrameLength - 100;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite)) // the reader closed: Windows shares no write
        {
            fs.Position = at;
            int b = fs.ReadByte();
            fs.Position = at;
            fs.WriteByte((byte)(b ^ 0xFF));
        }
        return (path, []);
    }

    [Fact]
    public void PiecesThatArriveEarlyAreHeldWithinTheBoundAndTheFileStillVerifies()
    {
        using var t = new TempDir();
        var (path, _) = Backwards(t);
        long held = 0, most = 0;
        var options = new ExtractOptions
        {
            MaxParallelBlocks = 1,
            MaxPendingBytes = BlockSize + 1,
            OnPending = n => { held = n; most = Math.Max(most, n); },
        };
        using var r = OsaReader.Open(path);
        var res = Extractor.Test(r, null, options, null, TestContext.Current.CancellationToken);
        Assert.True(res.FilesOk == 1, string.Join("; ", res.Errors));
        Assert.Empty(res.Errors);
        Assert.InRange(most, 1, BlockSize + 1);
        Assert.Equal(0, held);
    }

    /// <summary>One file that starts with a byte of block 1, then holds the whole of block 0, then 2,000 small pieces
    /// that alternate between blocks 0 and 1: block 0 arrives early, and the pieces change block at every step.</summary>
    private static string Alternating(TempDir t)
    {
        string path = t.Sub("alternating.osa");
        var rnd = new Random(9);
        var blocks = Enumerable.Range(0, 2).Select(_ => { var b = new byte[BlockSize]; rnd.NextBytes(b); return b; }).ToList();
        using var w = new OsaWriter(path);
        foreach (var b in blocks)
        {
            var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse("store", MethodRegistry.Default), b, CodecContext.None);
            w.WriteBlock(desc, BlockBody.Hash128(b), payload, b.Length);
        }
        var segments = new List<Segment> { new(1, 0, 3), new(0, 0, BlockSize) };
        for (int i = 0; i < 2000; i++) segments.Add(new(i % 2, i * 3, 3));
        var content = segments.SelectMany(s => blocks[s.Frame].Skip((int)s.Offset).Take((int)s.Length)).ToArray();
        w.Finish([new ArchiveEntry { Path = "f.bin", Kind = EntryKind.File, Size = content.Length, Hash = XxHash128.HashToUInt128(content), Segments = segments }],
            ct: TestContext.Current.CancellationToken);
        w.Commit(overwrite: false);
        return path;
    }

    [Fact]
    public void AFileVerifiedAfterwardsDecodesEachBlockOnceWhenTheyFitInMemory()
    {
        using var t = new TempDir();
        string path = Alternating(t);
        int decodes = 0;
        using var r = OsaReader.Open(path);
        var res = Extractor.Test(r, null, new ExtractOptions { MaxParallelBlocks = 1, MaxPendingBytes = 1, OnReserve = (_, _) => decodes++ },
            null, TestContext.Current.CancellationToken);
        Assert.True(res.FilesOk == 1, string.Join("; ", res.Errors));
        Assert.Equal(4, decodes); // each block once in block order, then once each for the file
    }

    [Fact]
    public void AFileVerifiedAfterwardsCannotMakeTestDecodeWithoutBound()
    {
        using var t = new TempDir();
        string path = Alternating(t);
        int decodes = 0;
        using var r = OsaReader.Open(path);
        // Too little memory to keep a block: the pieces would decode a block 2,000 times.
        var res = Extractor.Test(r, null, new ExtractOptions { MaxParallelBlocks = 1, MaxPendingBytes = 1, MemoryBudget = 3 * BlockSize, OnReserve = (_, _) => decodes++ },
            null, TestContext.Current.CancellationToken);
        // Not damage: the file is not checked, and says why, but it is not counted as failed.
        Assert.Equal(0, res.FilesFailed);
        Assert.Equal(0, res.FilesOk);
        Assert.Equal(1, res.FilesNotChecked);
        Assert.Empty(res.Errors);
        Assert.Contains(res.Warnings, w => w.Contains("f.bin") && w.Contains("memory limit"));
        Assert.InRange(decodes, 2, 20);
    }

    [Fact]
    public void ABlockTooLargeToKeepIsCountedWhileItsPiecesAreHashed()
    {
        using var t = new TempDir();
        string path = Alternating(t);
        int pieces = 0;
        var uncounted = new List<(long Block, long Used)>();
        using var r = OsaReader.Open(path);
        // A quarter of the budget holds no block: each is used, then given back, one at a time.
        Extractor.Test(r, null, new ExtractOptions
        {
            MaxParallelBlocks = 1,
            MaxPendingBytes = 1,
            MemoryBudget = 3 * BlockSize,
            OnVerifyPiece = (block, used) =>
            {
                pieces++;
                if (used < block) uncounted.Add((block, used));
            },
        }, null, TestContext.Current.CancellationToken);
        Assert.True(pieces > 2, $"{pieces} pieces hashed");
        Assert.Empty(uncounted);
    }

    [Fact]
    public void AFileVerifiedAfterwardsStillFailsOnADamagedBlock()
    {
        using var t = new TempDir();
        var (path, _) = Backwards(t, damageBlock1: true);
        using var r = OsaReader.Open(path);
        var res = Extractor.Test(r, null, new ExtractOptions { MaxParallelBlocks = 1, MaxPendingBytes = 1 }, null, TestContext.Current.CancellationToken);
        Assert.Equal(0, res.FilesOk);
        Assert.Equal(1, res.FilesFailed);
        Assert.Contains(res.Errors, e => e.Contains("f.bin"));
    }
}
