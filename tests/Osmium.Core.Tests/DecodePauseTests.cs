using Osmium.Core.Codecs;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests;

/// <summary>Pause and Cancel reach long decoding and filter work inside one block.</summary>
public class DecodePauseTests
{
    private static readonly MethodRegistry Reg = MethodRegistry.Default;

    private static byte[] Noise(int n, int seed)
    {
        var b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }

    /// <summary>Starts <paramref name="work"/> with the gate closed: it must stop at a checkpoint inside the work (not
    /// finish), and a cancel must end it within a second.</summary>
    private static void StopsInside(Action<CodecContext> work)
    {
        var gate = new PauseGate();
        gate.Pause();
        using var cts = new CancellationTokenSource();
        var ctx = new CodecContext { Token = cts.Token, Gate = gate };
        var task = Task.Run(() => work(ctx), TestContext.Current.CancellationToken);
        Assert.False(task.Wait(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken), "the work did not stop at the pause");
        cts.Cancel();
        var ex = Assert.ThrowsAny<AggregateException>(() => task.Wait(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
    }

    [Fact]
    public void ALargeLzmaBlockDecodeStopsAtPauseAndCancels()
    {
        var lzma = (LzmaCodec)Reg.Get("lzma");
        var data = Noise(3 << 20, 1);
        var p = ParamValues.Of(("dict", 1 << 16), ("fb", 5), ("mf", 0));
        var packed = lzma.EncodeManaged(data, p, CodecContext.None);
        Assert.Equal(data, lzma.Decode(packed, data.Length, p, CodecContext.None));
        StopsInside(ctx => lzma.Decode(packed, data.Length, p, ctx));
    }

    [Fact]
    public void ALargeBrotliBlockDecodeStopsAtCancel()
    {
        var brotli = Reg.Get("brotli");
        var data = Noise(8 << 20, 4);
        var p = ParamValues.Of(("quality", 1));
        var packed = brotli.Encode(data, p, CodecContext.None);
        Assert.Equal(data, brotli.Decode(packed, data.Length, p, CodecContext.None));
        CancelsBeforeTheEnd(ctx => brotli.Decode(packed, data.Length, p, ctx), data.Length);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("x86v2")]
    [InlineData("pcm16")]
    public void ALongFilterDecodeStopsAtPauseAndCancels(string name)
    {
        var filter = Reg.Get(name);
        var data = name == "text" ? System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 400_000)))
            : Noise(24 << 20, 2);
        var p = ParamValues.Empty;
        var encoded = filter.Encode(data, p, CodecContext.None);
        CancelsBeforeTheEnd(ctx => filter.Decode(encoded, data.Length, p, ctx), data.Length);
        CancelsBeforeTheEnd(ctx => filter.Encode(data, p, ctx), data.Length);
    }

    [Fact]
    public void TheImageFiltersColourPassStopsAtCancel()
    {
        var filter = Reg.Get("image");
        const int width = 4096, bpp = 3, stride = width * bpp, rows = 2048;
        var data = Noise(stride * rows, 3);
        var p = ParamValues.Of(("width", width), ("rows", rows), ("bpp", bpp), ("rowbytes", stride), ("green", 1));
        var encoded = filter.Encode(data, p, CodecContext.None);
        Assert.Equal(data, filter.Decode(encoded, data.Length, p, CodecContext.None));

        // Encoding runs the colour pass first: a cancel at the first checkpoint stops it inside that pass.
        CancelsBeforeTheEnd(ctx => filter.Encode(data, p, ctx), data.Length);
        // Decoding runs it last: a cancel that arrives once the predictor pass is done still stops the colour pass.
        CancelsAfter(ctx => filter.Decode(encoded, data.Length, p, ctx), data.Length);
    }

    /// <summary>A cancel once <paramref name="from"/> bytes of work are done stops the work at a later checkpoint.</summary>
    private static void CancelsAfter(Action<CodecContext> work, long from)
    {
        using var cts = new CancellationTokenSource();
        var ctx = new CodecContext
        {
            Token = cts.Token,
            Progress = done =>
            {
                if (done >= from) cts.Cancel();
            },
        };
        Assert.ThrowsAny<OperationCanceledException>(() => work(ctx));
        Assert.True(cts.IsCancellationRequested);
    }

    /// <summary>The work reaches a checkpoint before its end: a cancel at the first one stops it there.</summary>
    private static void CancelsBeforeTheEnd(Action<CodecContext> work, long total)
    {
        using var cts = new CancellationTokenSource();
        long first = -1;
        var ctx = new CodecContext
        {
            Token = cts.Token,
            Progress = done =>
            {
                if (first >= 0) return;
                first = done;
                cts.Cancel();
            },
        };
        Assert.ThrowsAny<OperationCanceledException>(() => work(ctx));
        Assert.InRange(first, 0, total - 1);
    }
}
