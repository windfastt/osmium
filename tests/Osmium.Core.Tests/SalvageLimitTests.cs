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
