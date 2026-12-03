using Osmium.Core.Filters;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests;

/// <summary>Every filter gives back its input at the sizes where its edge cases are: around its record and window sizes.</summary>
public class FilterBoundaryTests
{
    private static readonly int[] Sizes =
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 12, 13, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129, 255, 256, 257, 1023, 1024, 1025, 4095, 4096, 4097, 65535, 65536, 65537];

    public static TheoryData<string> Filters() => [.. MethodRegistry.Default.Filters.Select(f => f.Name)];

    private static IEnumerable<(string Kind, byte[] Data)> Inputs(int size)
    {
        var rnd = new Random(size);
        var random = new byte[size];
        rnd.NextBytes(random);
        yield return ("random", random);
        yield return ("zeros", new byte[size]);
        var calls = new byte[size];
        for (int i = 0; i < size; i++) calls[i] = (i % 5) switch { 0 => 0xE8, 1 => (byte)i, 4 => (byte)(i % 3 == 0 ? 0xFF : 0), _ => 0 };
        yield return ("calls", calls);
        var text = Synthetic.HostileText(size + 8)[..size];
        yield return ("text", text);
        var ramp = new byte[size];
        for (int i = 0; i < size; i++) ramp[i] = (byte)(i * 7);
        yield return ("ramp", ramp);
    }

    /// <summary>The default parameters and each value the tuner tries, one parameter at a time.</summary>
    private static IEnumerable<ParamValues> ParamSets(IMethod m, int size)
    {
        yield return ParamValues.Empty;
        foreach (var d in m.Params)
            foreach (var v in d.Dimension)
                if (v != d.Default) yield return ParamValues.Of((d.Name, v));
        if (m.Name == "pcm16")
            foreach (int ch in new[] { 1, 2, 3, 8 }) yield return ParamValues.Of(("channels", ch), ("offset", Math.Min(size, 3)));
        if (m.Name == "image2d")
            foreach (var (w, rows, bpp, rowBytes) in new[] { (1, 1, 1, 1), (5, 3, 3, 16), (7, 4, 4, 28), (16, 16, 1, 16), (9, 9, 3, 30) })
                yield return ParamValues.Of(("width", w), ("rows", rows), ("bpp", bpp), ("rowbytes", rowBytes), ("offset", Math.Min(size, 2)));
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public void RoundTripsAtBoundarySizes(string filter)
    {
        var m = MethodRegistry.Default.Get(filter);
        var failures = new List<string>();
        foreach (int size in Sizes)
            foreach (var (kind, data) in Inputs(size))
                foreach (var given in ParamSets(m, size))
                {
                    var p = m is MethodBase mb ? mb.Normalize(given) : given;
                    var encoded = m.Encode(data, p, CodecContext.None);
                    var decoded = m.Decode(encoded, data.Length, p, CodecContext.None);
                    if (!decoded.AsSpan().SequenceEqual(data)) failures.Add($"{size} bytes of {kind} with {p}");
                    if (m is SameLengthFilter && encoded.Length != data.Length) failures.Add($"{size} bytes of {kind} with {p}: {encoded.Length} bytes out");
                }
        Assert.True(failures.Count == 0, string.Join("\n", failures.Take(10)));
    }
}
