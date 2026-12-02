using Osmium.Core.Codecs;
using Osmium.Core.Codecs.Native;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests.Native;

/// <summary>
/// Native memory plus the managed buffers stays within what ArchiveBuilder reserves for a block
/// (max(EncodeMemory, DecodeMemory) of the pipeline + 2 × the block), and native memory alone within the cap the
/// wrapper passes (EncodeMemory − the bound-sized output + 1 MiB). During the call the input and the bound-sized
/// output coexist with native memory; the exact-length copy is made after native memory is freed.
/// </summary>
[Collection("Native encoders")]
public sealed class NativeMemoryTests
{
    private readonly ITestOutputHelper _out;
    public NativeMemoryTests(ITestOutputHelper output) => _out = output;

    private void Check(EncoderVectorTests.Case c, byte[] input)
    {
        var m = (MethodBase)MethodRegistry.Default.Get(c.Codec);
        var p = m.Normalize(ParamValues.Of(c.Params));
        var spec = PipelineSpec.Of(m, p);
        long len = input.Length;
        long reservation = Math.Max(spec.EncodeMemory(len), spec.DecodeMemory(len)) + 2 * len;
        ulong bound = c.Codec == "lzma" ? NativeBounds.Lzma((ulong)len) : NativeBounds.Zstd((ulong)len);
        ulong cap = NativeEncode.MemCap(m.EncodeMemory(p, len), bound);
        var output = m.Encode(input, p, new CodecContext { MaxThreads = 2 });
        var stats = NativeEncode.LastStats;
        long during = len + (long)bound + (long)stats.PeakBytes;
        long after = len + (long)bound + output.Length;
        _out.WriteLine($"{c.Id}: native peak {stats.PeakBytes >> 10} KiB (threads {stats.ThreadsUsed}), cap {cap >> 10} KiB, " +
                       $"with buffers {during >> 10} KiB, reservation {reservation >> 10} KiB");
        Assert.True(stats.PeakBytes <= cap, $"{c.Id}: native peak {stats.PeakBytes} above the cap {cap}");
        Assert.True(during <= reservation, $"{c.Id}: {during} bytes during the call, reservation {reservation}");
        Assert.True(after <= reservation, $"{c.Id}: {after} bytes with the copy, reservation {reservation}");
        Assert.Equal(0UL, stats.LiveBytesAfter);
    }

    [Fact]
    public void EveryGridCaseStaysWithinItsReservation()
    {
        NativeTestSupport.RequireNative();
        foreach (var c in EncoderVectorTests.Cases)
            Check(c, EncoderVectorTests.Input(c.Input));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void BalancedsLargestLzmaBlockFitsUnderTheCap(int threads)
    {
        NativeTestSupport.RequireNative();
        // Balanced: LZMA with a 32 MiB dictionary (Profiles.cs) on blocks of up to 64 MiB. The match finder allocates
        // all its memory before the first progress call, so stopping there shows the whole peak at once; a cap below
        // the need would have failed the block before any progress.
        var m = (MethodBase)MethodRegistry.Default.Get("lzma");
        var p = m.Normalize(ParamValues.Of(("dict", 32L << 20)));
        const int len = 64 << 20;
        var input = VectorInputs.Large(len, 21);
        using var cts = new CancellationTokenSource();
        var ctx = new CodecContext { Token = cts.Token, MaxThreads = threads, Progress = _ => cts.Cancel() };
        NativeEncode.TestAllowHelperThread = threads == 2;   // the library's two-thread mode (unused by Osmium)
        try
        {
            Assert.ThrowsAny<OperationCanceledException>(() => m.Encode(input, p, ctx));
        }
        finally
        {
            NativeEncode.TestAllowHelperThread = false;
        }
        var stats = NativeEncode.LastStats;
        ulong bound = NativeBounds.Lzma(len);
        long estimate = m.EncodeMemory(p, len);
        ulong cap = NativeEncode.MemCap(estimate, bound);
        var spec = PipelineSpec.Of(m, p);
        long reservation = Math.Max(spec.EncodeMemory(len), spec.DecodeMemory(len)) + 2L * len;
        _out.WriteLine($"threads {stats.ThreadsUsed}: native peak {stats.PeakBytes >> 20} MiB, cap {cap >> 20} MiB, " +
                       $"estimate {estimate >> 20} MiB, reservation {reservation >> 20} MiB");
        Assert.Equal((uint)threads, stats.ThreadsUsed);
        Assert.True(stats.PeakBytes <= cap, $"native peak {stats.PeakBytes} above the cap {cap}");
        Assert.True(len + (long)bound + (long)stats.PeakBytes <= reservation, "input, output and native memory exceed the reservation");
        // Subtracting the input and the exact-length copy as well would have left too little for this block.
        long withEveryBuffer = estimate - len - 2 * (long)bound + (1 << 20);
        Assert.True((long)stats.PeakBytes > withEveryBuffer, "the narrower cap would have been enough after all");
        Assert.Equal(0UL, stats.LiveBytesAfter);
    }

    private static readonly Lazy<byte[]> Input16 = new(() => VectorInputs.Large(16 << 20, 31));
    private static readonly Lazy<byte[]> Input72 = new(() => VectorInputs.Large(72 << 20, 32));

    /// <summary>One native Zstandard encode under the real cap, stopped at the first progress call (zstd allocates its
    /// whole workspace before it): the library's peak stays under the cap and, with the input and the bound-sized
    /// output, within the block's reservation, and nothing stays allocated.</summary>
    private void ZstdFits(int level, int window, bool ldm, byte[] input)
    {
        var m = (MethodBase)MethodRegistry.Default.Get("zstd");
        var p = m.Normalize(ParamValues.Of(("level", (long)level), ("wlog", (long)window), ("ldm", ldm ? 1L : 0L)));
        long len = input.Length;
        using var cts = new CancellationTokenSource();
        var ctx = new CodecContext { Token = cts.Token, Progress = _ => cts.Cancel() };
        try { m.Encode(input, p, ctx); }
        catch (OperationCanceledException) { }
        var stats = NativeEncode.LastStats;
        ulong bound = NativeBounds.Zstd((ulong)len);
        long estimate = m.EncodeMemory(p, len);
        ulong cap = NativeEncode.MemCap(estimate, bound);
        var spec = PipelineSpec.Of(m, p);
        long reservation = Math.Max(spec.EncodeMemory(len), spec.DecodeMemory(len)) + 2 * len;
        string id = $"level {level}, window {window}, ldm {(ldm ? 1 : 0)}, {len >> 20} MiB";
        _out.WriteLine($"{id}: native peak {stats.PeakBytes >> 20} MiB, estimate {(estimate - (long)bound) >> 20} MiB + output, cap {cap >> 20} MiB");
        Assert.True(stats.PeakBytes <= cap, $"{id}: native peak {stats.PeakBytes} above the cap {cap}");
        Assert.True(len + (long)bound + (long)stats.PeakBytes <= reservation, $"{id}: input, output and native memory exceed the reservation");
        Assert.Equal(0UL, stats.LiveBytesAfter);
        // The native estimate stays close: where the match tables outweigh the output, at most a quarter above the peak.
        long native = estimate - (long)bound;
        if (stats.PeakBytes > (ulong)len)
            Assert.True(native <= (long)(stats.PeakBytes * 1.25) + (2 << 20), $"{id}: estimate {native} far above the peak {stats.PeakBytes}");
    }

    /// <summary>Levels 20 to 22 with windows of 2^24 and 2^27 (where zstd also turns on long-distance matching): the
    /// library allocates 257 MiB at level 22, window 24, on 16 MiB, and 706 MiB at window 27 on 72 MiB; the estimate
    /// covers both.</summary>
    [Fact]
    public void ZstdLevels20To22WithLargeWindowsFitTheirEstimate()
    {
        NativeTestSupport.RequireNative();
        foreach (int level in new[] { 20, 21, 22 })
            foreach (bool ldm in new[] { false, true })
            {
                ZstdFits(level, 24, ldm, Input16.Value);
                ZstdFits(level, 27, ldm, Input72.Value);
            }
    }

    /// <summary>Every other level at window 24, with and without long-distance matching, and four levels at window 27
    /// with it.</summary>
    [Fact]
    public void ZstdAtEveryLevelFitsItsEstimate()
    {
        NativeTestSupport.RequireNative();
        for (int level = 1; level <= 19; level++)
            foreach (bool ldm in new[] { false, true })
                ZstdFits(level, 24, ldm, Input16.Value);
        foreach (int level in new[] { 9, 12, 16, 19 })
            ZstdFits(level, 27, true, Input72.Value);
    }
}
