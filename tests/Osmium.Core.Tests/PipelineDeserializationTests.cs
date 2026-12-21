using Osmium.Core.IO;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests;

/// <summary>A stored pipeline or parameter set is read exactly: the whole input, names in the one order the writer uses.</summary>
public class PipelineDeserializationTests
{
    private static readonly MethodRegistry Reg = MethodRegistry.Default;

    [Fact]
    public void APipelineWithTrailingBytesIsRefused()
    {
        var spec = PipelineSpec.Parse("delta+lzma", Reg);
        var blob = spec.Serialize();
        Assert.Equal(spec, PipelineSpec.Deserialize(blob, Reg));
        Assert.Throws<InvalidDataException>(() => PipelineSpec.Deserialize([.. blob, 0], Reg));
    }

    private static byte[] Params(params (string Name, long Value)[] values)
    {
        var w = new BlobWriter().U((ulong)values.Length);
        foreach (var (name, value) in values) w.Str(name).I(value);
        return w.ToArray();
    }

    [Fact]
    public void ParametersMustBeInAscendingOrderAndUnique()
    {
        Assert.Equal(ParamValues.Of(("a", 1), ("b", 2)), ParamValues.Deserialize(Params(("a", 1), ("b", 2))));
        Assert.Throws<InvalidDataException>(() => ParamValues.Deserialize(Params(("b", 2), ("a", 1))));
        Assert.Throws<InvalidDataException>(() => ParamValues.Deserialize(Params(("a", 1), ("a", 2))));
        // what the writer produces reads back unchanged
        var p = ParamValues.Of(("lc", 3), ("dict", 1 << 20), ("pb", 2), ("Z", 1));
        Assert.Equal(p, ParamValues.Deserialize(p.Serialize()));
    }

    [Fact]
    public void ADescriptorWithDuplicateParametersIsRefused()
    {
        var w = new BlobWriter().U(1).U((ulong)Reg.Get("lzma").Id).U(10).Bytes(Params(("lc", 3), ("lc", 4)));
        Assert.Throws<InvalidDataException>(() => BlockDescriptor.Deserialize(w.ToArray(), Reg));
    }
}
