using Osmium.Core.Codecs;
using Osmium.Core.Codecs.Native;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests.Native;

/// <summary>The match finder's helper thread is used only when the caller allows two threads, for a block of at least
/// 1 MiB, by one native LZMA encode at a time; the bytes are the same either way.</summary>
[Collection("Native encoders")]
public sealed class HelperThreadTests
{
    private static (MethodBase M, ParamValues P) Lzma()
    {
        var m = (MethodBase)MethodRegistry.Default.Get("lzma");
        return (m, m.Normalize(ParamValues.Of(("dict", 16L << 20), ("fb", 32L))));
    }

    [Fact]
    public void TheHelperThreadNeedsTwoThreadsAndAMebibyte()
    {
        NativeTestSupport.RequireNative();
        var (m, p) = Lzma();
        var big = EncoderVectorTests.Input("mixed-2m");
        var small = EncoderVectorTests.Input("mixed-256k");
        var one = m.Encode(big, p, new CodecContext { MaxThreads = 1 });
        Assert.Equal(1u, NativeEncode.LastStats.ThreadsUsed);
        var two = m.Encode(big, p, new CodecContext { MaxThreads = 2 });
        Assert.Equal(2u, NativeEncode.LastStats.ThreadsUsed);
        Assert.Equal(one, two);
        m.Encode(small, p, new CodecContext { MaxThreads = 2 });
        Assert.Equal(1u, NativeEncode.LastStats.ThreadsUsed);
    }

    [Fact]
    public void OnlyOneEncodeAtATimeGetsTheHelperThread()
    {
        NativeTestSupport.RequireNative();
        var (m, p) = Lzma();
        var big = VectorInputs.Large(16 << 20, 41);
        var second = EncoderVectorTests.Input("mixed-2m");
        byte[]? secondOutput = null;
        uint secondThreads = 0;
        var ctx = new CodecContext
        {
            MaxThreads = 2,
            Progress = _ =>
            {
                if (secondOutput != null) return;
                // While this encode holds the helper thread, another encode on another thread runs with one.
                var t = new Thread(() =>
                {
                    secondOutput = m.Encode(second, p, new CodecContext { MaxThreads = 2 });
                    secondThreads = NativeEncode.LastStats.ThreadsUsed;
                });
                t.Start();
                t.Join();
            },
        };
        m.Encode(big, p, ctx);
        Assert.Equal(2u, NativeEncode.LastStats.ThreadsUsed);
        Assert.Equal(1u, secondThreads);
        var again = m.Encode(second, p, new CodecContext { MaxThreads = 2 });
        Assert.Equal(2u, NativeEncode.LastStats.ThreadsUsed);   // released again
        Assert.Equal(again, secondOutput);
    }
}
