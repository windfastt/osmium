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
    public void ManyCopiesOfAnotherArchivesIndexAreSetAsideInTimeThatGrowsWithTheFile()
    {
        using var t = new TempDir();
        string archive = Write(t.Sub("a.osa"), [("a.txt", "alpha"u8.ToArray()), ("b.txt", "beta"u8.ToArray())]);
        // Another archive's index frame with its footer (it names that archive), and the same frame without one.
        var other = File.ReadAllBytes(Write(t.Sub("o.osa"), [("other.txt", "gamma"u8.ToArray())]));
        var otherIndex = IndexFrameOf(t.Sub("o.osa"));
        byte[] withFooter = [.. otherIndex, .. other[^Osa.FooterSize..]];
        const int n = 20_000;
        string crafted = InsertBeforeIndex(archive, t.Sub("copies.osa"), Enumerable.Repeat(withFooter, n).Concat(Enumerable.Repeat(otherIndex, n)));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var res = Salvage.Run(crafted, t.Sub("out"), null, new SalvageOptions(), Ct);
        clock.Stop();
        Assert.Equal(2, res.FilesRecovered);
        Assert.Equal(2 * n, res.Frames.Count(f => f.IsIndex && f.State == SalvageFrameState.Ignored));
        // Each copy checked against every frame takes about half a minute here; well under a second when not.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"{clock.Elapsed.TotalSeconds:N1} s");
    }

    [Fact]
    public void EveryAttemptToAuthenticateTheIndexIsCharged()
    {
        using var t = new TempDir();
        string archive = Write(t.Sub("enc.osa"), [("a.txt", new byte[5000])], options: new OsaWriterOptions { Password = "pw", KdfIterations = 1000 });
        byte[] id;
        EncryptionInfo info;
        using (var r = OsaReader.Open(archive, () => "pw")) (id, info) = (r.Header.ArchiveId, r.Header.Encryption!);
        using var key = ArchiveKey.Derive("pw", info, new Osmium.Core.Crypto.KdfRun { Policy = Osmium.Core.Crypto.ProtectionPolicy.AllowWeak });
        // Twelve header candidates, none of them the one the index binds: each is a whole decryption of the index.
        var wrong = Enumerable.Range(1, 11).Select(i => new byte[40 + i]).ToList();
        using var src = new SalvageSource(archive);
        var scanner = new FrameScanner(src, Reg, null, Ct)
        {
            ArchiveEncrypted = true,
            Key = new KeyMaterial(key, id, new byte[40], wrong),
        };
        var frames = scanner.ScanAll(0);
        var index = Assert.Single(frames, f => f.IsIndex);
        Assert.Equal(SalvageFrameState.Damaged, index.State);
        Assert.True(scanner.BytesChecked >= 12 * index.BodyLength, $"{scanner.BytesChecked:N0} bytes checked for 12 attempts of {index.BodyLength:N0}");
    }

    [Fact]
    public void AfterManyFramesThatAreNotThisArchivesTheRestAreCountedNotListed()
    {
        using var t = new TempDir();
        string archive = Write(t.Sub("a.osa"), [("a.txt", "alpha"u8.ToArray())]);
        // 3,000 empty frames that say they are encrypted, in an archive that is not: each is set aside at once.
        var fake = new byte[Osa.FrameHeaderSize];
        Osa.FrameMagic.CopyTo(fake);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fake.AsSpan(4), Osa.FrameFlagEncrypted);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(fake.AsSpan(8), 7);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fake.AsSpan(24), Osa.Crc(fake.AsSpan(0, 24)));
        string crafted = InsertBeforeIndex(archive, t.Sub("noise.osa"), Enumerable.Repeat(fake, 3000));
        var res = Salvage.Run(crafted, t.Sub("out"), null, new SalvageOptions { MaxNotIntactListed = 100 }, Ct);
        Assert.Equal(1, res.FilesRecovered);
        Assert.InRange(res.Frames.Count, 100, 110);
        Assert.Contains(res.Notes, n => n.Contains($"{2900:N0}") && n.Contains("not listed"));
    }

    /// <summary>A frame header that checks out (marker and CRC), whatever follows it.</summary>
    private static byte[] FrameHeader(uint flags, ulong number, long bodyLength)
    {
        var h = new byte[Osa.FrameHeaderSize];
        Osa.FrameMagic.CopyTo(h);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), flags);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(8), number);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(16), bodyLength);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24), Osa.Crc(h.AsSpan(0, 24)));
        return h;
    }

    [Fact]
    public void ABlockMadePlaintextBehindManyStrayFramesStillRefusesTheArchive()
    {
        using var t = new TempDir();
        var rnd = new Random(3);
        var files = Enumerable.Range(0, 3).Select(i => ($"f{i}.bin", Enumerable.Range(0, 4000).Select(_ => (byte)rnd.Next()).ToArray())).ToList();
        string archive = Write(t.Sub("enc.osa"), files, options: new OsaWriterOptions { Password = "pw", KdfIterations = 1000 });
        List<BlockInfo> blocks;
        using (var r = OsaReader.Open(archive, () => "pw")) blocks = [.. r.Blocks];
        var b = File.ReadAllBytes(archive);
        // Block 2's frame header without the encrypted flag, at the place the authenticated index gives.
        FrameHeader(0, 2, blocks[2].FrameLength - Osa.FrameHeaderSize).CopyTo(b, blocks[2].Offset);
        // Block 1's bytes replaced by empty plaintext frames, each set aside at once, right up to it.
        Array.Clear(b, (int)blocks[1].Offset, (int)blocks[1].FrameLength);
        for (long at = blocks[1].Offset; at + Osa.FrameHeaderSize <= blocks[2].Offset; at += Osa.FrameHeaderSize)
            FrameHeader(0, 7, 0).CopyTo(b, at);
        File.WriteAllBytes(t.Sub("downgraded.osa"), b);

        string dest = t.Sub("out");
        Assert.Throws<Osmium.Core.Crypto.ModifiedArchiveException>(() => Salvage.Run(t.Sub("downgraded.osa"), dest, () => "pw", new SalvageOptions { MaxNotIntactListed = 20 }, Ct));
        Assert.False(Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any());
    }

    [Fact]
    public void FramesSetAsideAndDamagedFramesInTurnAreListedWithinTheBoundToo()
    {
        using var t = new TempDir();
        string archive = Write(t.Sub("a.osa"), [("a.txt", "alpha"u8.ToArray())]);
        // In an archive that is not encrypted, an empty frame that says it is (set aside), then one whose type and
        // number disagree (damaged): neither has a body to check, and no two of one kind follow one another.
        var pair = FrameHeader(Osa.FrameFlagEncrypted, 7, 0).Concat(FrameHeader(Osa.FrameFlagIndex, 7, 0)).ToArray();
        string crafted = InsertBeforeIndex(archive, t.Sub("noise.osa"), Enumerable.Repeat(pair, 1500));
        var res = Salvage.Run(crafted, t.Sub("out"), null, new SalvageOptions { MaxNotIntactListed = 100 }, Ct);
        Assert.Equal(1, res.FilesRecovered);
        Assert.InRange(res.Frames.Count, 100, 110);
        Assert.Contains(res.Notes, n => n.Contains($"{2900:N0}") && n.Contains("not listed"));
    }

    [Fact]
    public void BlocksThatAllFailAuthenticationBehindManyStrayFramesStillRefuseTheArchive()
    {
        using var t = new TempDir();
        var rnd = new Random(5);
        var files = Enumerable.Range(0, 3).Select(i => ($"f{i}.bin", Enumerable.Range(0, 4000).Select(_ => (byte)rnd.Next()).ToArray())).ToList();
        string archive = Write(t.Sub("enc.osa"), files, options: new OsaWriterOptions { Password = "pw", KdfIterations = 1000 });
        List<BlockInfo> blocks;
        using (var r = OsaReader.Open(archive, () => "pw")) blocks = [.. r.Blocks];
        var b = File.ReadAllBytes(archive);
        // Blocks 1 and 2 changed, so they do not authenticate, as when the archive only claims to be encrypted; block 0's
        // bytes replaced by damaged frames (type and number disagree), enough to fill the list before them.
        foreach (var k in blocks.Skip(1)) b[k.Offset + k.FrameLength - 1] ^= 0xFF;
        Array.Clear(b, (int)blocks[0].Offset, (int)blocks[0].FrameLength);
        for (long at = blocks[0].Offset; at + Osa.FrameHeaderSize <= blocks[1].Offset; at += Osa.FrameHeaderSize)
            FrameHeader(Osa.FrameFlagIndex | Osa.FrameFlagEncrypted, 7, 0).CopyTo(b, at);
        File.WriteAllBytes(t.Sub("noisy.osa"), b);
        string dest = t.Sub("out");
        Assert.Throws<Osmium.Core.Crypto.ModifiedArchiveException>(() => Salvage.Run(t.Sub("noisy.osa"), dest, () => "pw", new SalvageOptions { MaxNotIntactListed = 20 }, Ct));
        Assert.False(Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any());
    }

    [Fact]
    public void AFileWhoseOtherBlockFailsToDecodeIsLostNotWaitingForANewerVersion()
    {
        using var t = new TempDir();
        var a = new byte[3000];
        var b = new byte[4000];
        new Random(1).NextBytes(a);
        new Random(2).NextBytes(b);
        string path = t.Sub("a.osa");
        using (var w = new OsaWriter(path))
        {
            var (d0, p0) = PipelineExecutor.Encode(PipelineSpec.Parse("deflate", Reg), a, CodecContext.None);
            var (d1, p1) = PipelineExecutor.Encode(PipelineSpec.Parse("store", Reg), b, CodecContext.None);
            w.WriteBlock(d0, BlockBody.Hash128(a), p0, a.Length);
            w.WriteBlock(d1, BlockBody.Hash128(b), p1, b.Length);
            byte[] both = [.. a, .. b];
            w.Finish([
                new ArchiveEntry { Path = "both.bin", Kind = EntryKind.File, Size = both.Length, Hash = XxHash128.HashToUInt128(both),
                    Segments = [new Segment(0, 0, a.Length), new Segment(1, 0, b.Length)] },
                new ArchiveEntry { Path = "new.bin", Kind = EntryKind.File, Size = a.Length, Hash = XxHash128.HashToUInt128(a),
                    Segments = [new Segment(0, 0, a.Length)] },
            ], ct: TestContext.Current.CancellationToken);
            w.Commit(overwrite: false);
        }
        long block1;
        using (var r = OsaReader.Open(path)) block1 = r.Blocks[1].Offset;
        // Block 1's raw hash is changed and its prefix CRC made to match: its body checks out, its content does not.
        var bytes = File.ReadAllBytes(path);
        int body = (int)block1 + Osa.FrameHeaderSize, descLength = bytes[body];
        bytes[body + 1 + descLength] ^= 1;
        int at = body + 1 + descLength + 16 + 8;
        while ((bytes[at] & 0x80) != 0) at++;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + 1), Osa.Crc(bytes.AsSpan(body, at + 1 - body)));
        File.WriteAllBytes(path, bytes);

        // A version that does not know deflate: block 0 needs a newer one.
        var older = new MethodRegistry(Reg.All.Where(m => m is not Codecs.DeflateCodec));
        var res = Salvage.Run(path, t.Sub("out"), null, new SalvageOptions { Registry = older }, Ct);
        Assert.Equal(["new.bin"], res.NeedNewerVersion.Select(l => l.Path));
        Assert.Equal(["both.bin"], res.Lost.Select(l => l.Path));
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
