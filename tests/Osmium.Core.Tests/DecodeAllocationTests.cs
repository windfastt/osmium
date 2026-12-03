using Osmium.Core.Codecs.Cm2;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests;

/// <summary>A decoder fails before it allocates an output its input cannot fill, and an empty block costs nothing.</summary>
public class DecodeAllocationTests
{
    private static readonly MethodRegistry Reg = MethodRegistry.Default;

    [Fact]
    public void TheTextFilterFailsBeforeAllocatingAnOutputItsInputCannotFill()
    {
        var text = Reg.Get("text");
        var encoded = text.Encode(Synthetic.Text(2000), ParamValues.Empty, CodecContext.None);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => text.Decode(encoded, 512 << 20, ParamValues.Empty, CodecContext.None));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1 << 20, $"{allocated:N0} bytes allocated for a 512 MiB output from {encoded.Length} bytes");
        // the declared size that the stream does hold still decodes
        Assert.Equal(Synthetic.Text(2000), text.Decode(encoded, 2000, ParamValues.Empty, CodecContext.None));
    }

    [Fact]
    public void TheTextFilterStillDecodesItsDensestStream()
    {
        // one 32-letter dictionary word repeated: the body is one code byte per 32 output bytes
        string word = new('q', 31);
        var data = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(word + "z ", 4000)));
        var text = Reg.Get("text");
        var encoded = text.Encode(data, ParamValues.Empty, CodecContext.None);
        Assert.Equal(data, text.Decode(encoded, data.Length, ParamValues.Empty, CodecContext.None));
    }

    [Fact]
    public void AnEmptyCm2BlockDecodesWithoutBuildingTheModel()
    {
        var cm2 = Reg.Get("cm2");
        var p = ParamValues.Of(("mem", Cm2Method.MaxMem));
        var payload = cm2.Encode(Array.Empty<byte>(), p, CodecContext.None);
        cm2.Decode(payload, 0, p, CodecContext.None); // warm up
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Empty(cm2.Decode(payload, 0, p, CodecContext.None));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 64 << 10, $"{allocated:N0} bytes allocated to decode an empty block");
        // the stream must still be exactly the encoder's
        Assert.Throws<InvalidDataException>(() => cm2.Decode(new byte[][] { payload, [0] }.SelectMany(b => b).ToArray(), 0, p, CodecContext.None));
        Assert.Throws<InvalidDataException>(() => cm2.Decode(payload.AsMemory(0, payload.Length - 1), 0, p, CodecContext.None));
    }
}
