using Osmium.Core.IO;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests;

/// <summary>
/// Stage sizes no encoder can produce fail their block before any stage is decoded; the descriptor itself still reads,
/// so that an archive's index opens and only that block fails.
/// </summary>
public class DescriptorStrictnessTests
{
    private static readonly MethodRegistry Reg = MethodRegistry.Default;

    /// <summary>A descriptor with the given stages (method name, stage input size), default parameters.</summary>
    private static BlockDescriptor Descriptor(params (string Method, long Size)[] stages)
    {
        var w = new BlobWriter().U((ulong)stages.Length);
        foreach (var (method, size) in stages) w.U((ulong)Reg.Get(method).Id).U((ulong)size).Bytes(ParamValues.Empty.Serialize());
        return BlockDescriptor.DeserializeOrStandIn(w.ToArray(), Reg, "block 3");
    }

    /// <summary>Decodes a block whose last stage is store, with a payload of its declared size.</summary>
    private static Exception Refusal(BlockDescriptor d) =>
        Assert.Throws<CorruptDataException>(() => PipelineExecutor.Decode(d, new byte[d.InputSizes[^1]], CodecContext.None));

    [Theory]
    [InlineData("delta")]
    [InlineData("x86")]
    [InlineData("x86v2")]
    [InlineData("transpose")]
    [InlineData("arm64")]
    public void ASameLengthStageWhoseSizesDifferFailsItsBlock(string filter)
    {
        var e = Refusal(Descriptor((filter, 1000), ("store", 999)));
        Assert.StartsWith($"Invalid pipeline: {filter} keeps the length", e.Message);
        Assert.Equal(new byte[1000], PipelineExecutor.Decode(Descriptor((filter, 1000), ("store", 1000)), new byte[1000], CodecContext.None));
    }

    [Fact]
    public void ATextStageThatWouldGrowMoreThan32TimesFailsItsBlock()
    {
        Assert.StartsWith("Invalid pipeline: text cannot give", Refusal(Descriptor(("text", 32 * 100 + 1), ("store", 100))).Message);
        Assert.StartsWith("Invalid pipeline: text cannot give", Refusal(Descriptor(("text", 1 << 30), ("store", 1))).Message);
        // at most 32 times: the sizes pass, and the text stream itself is what fails
        Assert.IsType<InvalidDataException>(Assert.ThrowsAny<Exception>(
            () => PipelineExecutor.Decode(Descriptor(("text", 32 * 100), ("store", 100)), new byte[100], CodecContext.None)));
    }

    public static TheoryData<string> RealPipelines() =>
        ["delta+lzma", "x86+deflate", "x86v2+zstd", "transpose(stride=4)+store", "text+lzma", "text+delta+store", "delta+text+store"];

    [Theory]
    [MemberData(nameof(RealPipelines))]
    public void BlocksTheEncoderWritesStillDecode(string pipeline)
    {
        foreach (var data in new[] { Array.Empty<byte>(), [65], Synthetic.Text(5000), Synthetic.HostileText(3000) })
        {
            var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse(pipeline, Reg), data, CodecContext.None);
            var read = BlockDescriptor.Deserialize(desc.Serialize(), Reg);
            Assert.Equal(data, PipelineExecutor.Decode(read, payload, CodecContext.None));
        }
    }
}
