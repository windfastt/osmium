using System.Buffers.Binary;
using Osmium.Core.Container;

namespace Osmium.Core.Tests;

/// <summary>The end of an archive: a footer that is missing or does not match is damage; a header copy of a newer
/// writer is part of the archive.</summary>
public sealed class SalvageEndTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (string Path, Dictionary<string, byte[]> Files) Archive(TempDir t)
    {
        var files = SpareArchives.Files(3, 3000);
        return (SalvageLimitTests.Write(t.Sub("a.osa"), files.Select(f => (f.Key, f.Value))), files);
    }

    [Fact]
    public void ACutFooterIsDamageThoughEveryFileComesBack()
    {
        using var t = new TempDir();
        var (path, files) = Archive(t);
        var b = File.ReadAllBytes(path);
        File.WriteAllBytes(t.Sub("cut.osa"), b[..^Osa.FooterSize]);

        var res = Salvage.Run(t.Sub("cut.osa"), t.Sub("out"), null, null, Ct);
        Assert.Equal(files.Count, res.FilesRecovered);
        Assert.Contains(res.Notes, n => n.Contains("the end of the archive is missing", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("the archive is damaged", res.Summary().Last());
    }

    [Fact]
    public void AFooterThatDoesNotPointAtTheFileListIsDamage()
    {
        using var t = new TempDir();
        var (path, files) = Archive(t);
        var b = File.ReadAllBytes(path);
        // A footer whose CRC checks out, but whose index offset is off by one.
        var footer = b.AsSpan(b.Length - Osa.FooterSize);
        BinaryPrimitives.WriteInt64LittleEndian(footer, BinaryPrimitives.ReadInt64LittleEndian(footer) - 1);
        BinaryPrimitives.WriteUInt32LittleEndian(footer[24..], Osa.Crc(footer[..24]));
        File.WriteAllBytes(t.Sub("off.osa"), b);

        var res = Salvage.Run(t.Sub("off.osa"), t.Sub("out"), null, null, Ct);
        Assert.Equal(files.Count, res.FilesRecovered);
        Assert.Contains(res.Notes, n => n.Contains("footer", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("the archive is damaged", res.Summary().Last());
    }

    [Fact]
    public void AShortenedMiddleBlockWithALostFooter()
    {
        using var t = new TempDir();
        var (path, files) = Archive(t);
        long start, end;
        using (var r = OsaReader.Open(path)) (start, end) = (r.Blocks[1].Offset + 100, r.Blocks[1].Offset + 1100);
        var b = File.ReadAllBytes(path);
        File.WriteAllBytes(t.Sub("short.osa"), [.. b[..(int)start], .. b[(int)end..^Osa.FooterSize]]);

        var res = Salvage.Run(t.Sub("short.osa"), t.Sub("out"), null, null, Ct);
        Assert.Equal(files.Count - 1, res.FilesRecovered);
        Assert.Single(res.Lost);
        Assert.Contains(res.Notes, n => n.Contains("the end of the archive is missing", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, res.ExitCode);
    }

    [Fact]
    public void AHeaderCopyOfANewerWriterIsNotUnrecognizedData()
    {
        using var t = new TempDir();
        var files = SpareArchives.Files(3, 2500);
        string path = SpareArchives.Write(t.Sub("a.osa"), files, new OsaWriterOptions { SpareCopies = SpareCopyPolicy.Always });
        var tail = SpareArchives.TailOf(path);
        // A trailer flag this version does not know: a newer writer's header copy, not damage (FORMAT §4.1).
        string newer = SpareArchives.Damage(path, t.Sub("newer.osa"), b =>
        {
            var trailer = SpareTrailer.Read(b.AsSpan((int)tail.TrailerOffset, SpareCopies.TrailerSize))!.Value;
            (trailer with { Flags = 1 }).Write(b.AsSpan((int)tail.TrailerOffset, SpareCopies.TrailerSize));
        });

        var res = Salvage.Run(newer, t.Sub("out"), null, null, Ct);
        Assert.Equal(files.Count, res.FilesRecovered);
        Assert.Equal(0, res.UnrecognizedBytes);
        Assert.True(res.Complete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewerWritersHeaderCopyIsFoundAfterTheSpareIndexWhenTheIndexIsDamaged(bool paddingUsed)
    {
        using var t = new TempDir();
        var files = SpareArchives.Files(3, 2500);
        string path = SpareArchives.Write(t.Sub("a.osa"), files, new OsaWriterOptions { SpareCopies = SpareCopyPolicy.Always });
        var tail = SpareArchives.TailOf(path);
        // The index frame is damaged, so the header copy can only be found after the spare copy of the index frame.
        string damaged = SpareArchives.Damage(path, t.Sub("damaged.osa"), b => b[tail.IndexOffset + 40] ^= 1);
        string newer = SpareArchives.Damage(damaged, t.Sub("newer.osa"), b =>
        {
            var trailer = SpareTrailer.Read(b.AsSpan((int)tail.TrailerOffset, SpareCopies.TrailerSize))!.Value;
            (trailer with { Flags = 1 }).Write(b.AsSpan((int)tail.TrailerOffset, SpareCopies.TrailerSize));
            // A newer writer may put something in the padding.
            if (paddingUsed) b[tail.TrailerOffset - 1] = 0x5A;
        });

        var expected = Salvage.Run(damaged, t.Sub("out1"), null, null, Ct);
        var res = Salvage.Run(newer, t.Sub("out2"), null, null, Ct);
        Assert.True(res.IndexRecovered);
        Assert.Equal(files.Count, res.FilesRecovered);
        Assert.True(expected.UnrecognizedBytes > 0);
        Assert.Equal(expected.UnrecognizedBytes, res.UnrecognizedBytes);
        Assert.Equal(expected.UnrecognizedRanges, res.UnrecognizedRanges);
    }
    [Fact]
    public void ANewerHeaderCopyThatDoesNotMatchIsCheckedOnceHoweverManyTrailersItsPaddingHolds()
    {
        using var t = new TempDir();
        var files = SpareArchives.Files(3, 2500);
        string path = SpareArchives.Write(t.Sub("a.osa"), files, new OsaWriterOptions { SpareCopies = SpareCopyPolicy.Always });
        var tail = SpareArchives.TailOf(path);
        var trailer = tail.Trailer!.Value;
        long padStart = tail.HeaderCopyOffset + trailer.HeaderLength;
        string crafted = SpareArchives.Damage(path, t.Sub("crafted.osa"), b =>
        {
            b[tail.IndexOffset + 40] ^= 1; // the index frame is damaged, so the copy is looked for after the spare copy
            b[tail.HeaderCopyOffset + 16] ^= 1; // the copy's id is not this archive's
            // Its padding holds a newer writer's trailer at every place one could stand, each naming its own place.
            for (long at = 0; at + SpareCopies.TrailerSize <= trailer.PaddingLength + SpareCopies.TrailerSize; at += SpareCopies.TrailerSize)
                new SpareTrailer(1, trailer.HeaderLength, at).Write(b.AsSpan((int)(padStart + at), SpareCopies.TrailerSize));
        });
        Assert.True(trailer.PaddingLength / SpareCopies.TrailerSize > 50);

        int checks = 0;
        var res = Salvage.Run(crafted, t.Sub("out"), null, new SalvageOptions { OnHeaderCheck = () => checks++ }, Ct);
        Assert.True(res.IndexRecovered);
        Assert.Equal(files.Count, res.FilesRecovered);
        Assert.True(res.UnrecognizedBytes > 0);
        Assert.True(checks <= 4, $"the header copy was checked {checks} times");
    }
}
