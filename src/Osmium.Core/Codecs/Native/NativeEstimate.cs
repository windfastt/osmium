namespace Osmium.Core.Codecs.Native;

/// <summary>
/// What the native encoders allocate for one block, for the codecs' EncodeMemory when the native encoders run
/// (NativeEncoders.EncodesNatively). NativeMemoryTests compares every figure here with the peak the library reports.
/// </summary>
internal static class NativeEstimate
{
    private const long OneMiB = 1L << 20;

    /// <summary>
    /// Zstandard. The library is told the block's size, so zstd shrinks its match tables to the window
    /// (ZSTD_adjustCParams: the hash table to window + 1, the chain table so that its cycle fits the window), and it
    /// reads the input in place, so no window-sized copy of the input is made. The figure: the hash table; the chain
    /// table, except for the fast strategy and the row match finder (greedy to lazy2 above window 14), which keeps one
    /// tag byte per hash entry instead; for the optimal strategies the 3-byte hash table and the parser's state; the
    /// long-distance tables when they are asked for or zstd turns them on (optimal strategies at window 27 and above),
    /// 2^(window - 4) bytes for fast and dfast, 2^(window - 3) for greedy, lazy and lazy2, 2^(window - 2) for btlazy2 to
    /// btultra and 2^(window - 1) for btultra2 (as measured with Zstandard 1.5.7 and 1.6.0); an eighth more and 2 MiB for the
    /// per-block buffers. Blocks of up to 256 KiB use other zstd parameter tables, so for
    /// them every table is counted. The wrapper's bound-sized output comes on top, and the exact-length copy is made
    /// after the library's memory is freed, so the result is the larger of the two plus the output.
    /// </summary>
    public static long Zstd(int hashLog, int chainLog, int strategy, int windowLog, bool ldm, long len)
    {
        int w = windowLog;
        int hash = Math.Min(hashLog, w + 1);
        int cycle = chainLog - (strategy >= 6 ? 1 : 0);
        int chain = cycle > w ? chainLog - (cycle - w) : chainLog;
        bool small = len <= 256L << 10;
        bool rowMatchFinder = !small && strategy is >= 3 and <= 5 && w > 14;
        long tables = 4L << hash;
        if (rowMatchFinder) tables += 1L << hash;
        else if (small || strategy != 1) tables += 4L << chain;
        if (small || strategy >= 7) tables += (4L << Math.Min(17, w)) + (256L << 10);
        if (ldm || strategy >= 7 && w >= 27)
        {
            int k = 4 - (strategy >= 3 ? 1 : 0) - (strategy >= 6 ? 1 : 0) - (strategy >= 9 ? 1 : 0);
            tables += 1L << Math.Max(10, w - k);
        }
        long native = tables + tables / 8 + 2 * OneMiB;
        long output = OutputBound(len);
        return Math.Max(native, output) + output;
    }

    /// <summary>ZSTD_compressBound without the 2 GiB input limit, so the planner can ask about any block.</summary>
    private static long OutputBound(long len) => len + (len >> 8) + (len < 128L << 10 ? ((128L << 10) - len) >> 11 : 0);
}
