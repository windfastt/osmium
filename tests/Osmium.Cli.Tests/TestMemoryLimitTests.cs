using System.IO.Hashing;
using Osmium.Core.Container;
using Osmium.Core.Pipeline;

namespace Osmium.Cli.Tests;

/// <summary>A test that cannot check a file within the memory it is given says so, with its own exit code, and never
/// calls the file damaged.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class TestMemoryLimitTests : IDisposable
{
    private const int BlockSize = 512 << 10;
    private readonly string _dir = TestFolder.Create("osmium-cli-");

    public TestMemoryLimitTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        TestFolder.Delete(_dir);
    }

    /// <summary>One intact file that starts with a byte of block 1, then holds the whole of block 0 and of block 1, then
    /// 2,000 small pieces that alternate between the two blocks: whichever block decodes first, its pieces arrive early.</summary>
    private string Alternating()
    {
        string path = Path.Combine(_dir, "alternating.osa");
        var rnd = new Random(9);
        var blocks = Enumerable.Range(0, 2).Select(_ => { var b = new byte[BlockSize]; rnd.NextBytes(b); return b; }).ToList();
        using var w = new OsaWriter(path);
        foreach (var b in blocks)
        {
            var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse("store", MethodRegistry.Default), b, CodecContext.None);
            w.WriteBlock(desc, BlockBody.Hash128(b), payload, b.Length);
        }
        var segments = new List<Segment> { new(1, 0, 3), new(0, 0, BlockSize), new(1, 0, BlockSize) };
        for (int i = 0; i < 2000; i++) segments.Add(new(i % 2, i * 3, 3));
        var content = segments.SelectMany(s => blocks[s.Frame].Skip((int)s.Offset).Take((int)s.Length)).ToArray();
        w.Finish([new ArchiveEntry { Path = "f.bin", Kind = EntryKind.File, Size = content.Length, Hash = XxHash128.HashToUInt128(content), Segments = segments }],
            ct: TestContext.Current.CancellationToken);
        w.Commit(overwrite: false);
        return path;
    }

    [Fact]
    public async Task AFileThatCannotBeCheckedWithinTheMemoryGivenIsNotCalledDamaged()
    {
        string path = Alternating();
        var small = await CliRunner.RunAsync(["t", path, "--mem", "1M"]);
        Assert.Equal(4, small.ExitCode);
        Assert.StartsWith("NOT VERIFIED — 1 file(s) could not be checked within the memory limit", small.Output);
        Assert.Contains("f.bin", small.Error);
        Assert.DoesNotContain("FAILED", small.Output);
        Assert.DoesNotContain("error:", small.Error);

        var enough = await CliRunner.RunAsync(["t", path]);
        Assert.Equal(0, enough.ExitCode);
        Assert.StartsWith("OK — 1 file(s)", enough.Output);
    }
}
