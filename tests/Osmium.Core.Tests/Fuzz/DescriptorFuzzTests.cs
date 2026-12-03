using Osmium.Core.IO;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests.Fuzz;

/// <summary>
/// Seeded fuzzing of crafted blocks: descriptors (stages, sizes, parameters) and payloads that a writer never makes but
/// anyone can put in an archive with valid checksums. Reading the descriptor and decoding the block may only fail as
/// damage or as "needs a newer version"; each case ends within <see cref="FuzzRun.CaseBudget"/>, and allocates at most
/// twice the decode memory the pipeline declares for the block (what a reader charges before decoding) plus 64 MiB.
/// Blocks whose declared memory is above a reader's usual budget are only read, not decoded.
/// </summary>
public class DescriptorFuzzTests
{
    private static readonly MethodRegistry Reg = MethodRegistry.Default;
    private const long DecodeBudget = 512L << 20;

    public static TheoryData<string> Pipelines() =>
    [
        "store", "deflate", "brotli", "zstd", "lzma", "bzip2", "ppmd", "cm(mem=16)", "cm2(mem=16)",
        "x86+lzma", "arm64+zstd", "delta(stride=4)+deflate", "transpose(stride=4)+store", "pcm16(channels=2)+zstd",
        "image(width=16,rows=8,bpp=3,rowbytes=48)+deflate", "text+lzma", "text+store", "x86v2+store", "delta+text+bzip2",
    ];

    [Theory]
    [MemberData(nameof(Pipelines))]
    public void CraftedBlocksFailOnlyAsDamage(string pipeline)
    {
        var spec = PipelineSpec.Parse(pipeline, Reg);
        var raw = pipeline.Contains("text") ? Synthetic.Text(4000) : Synthetic.HostileText(3000);
        var (desc, payload) = PipelineExecutor.Encode(spec, raw, CodecContext.None);
        var descriptor = desc.Serialize();
        var failures = new List<string>();
        int cases = FuzzRun.Cases * 4;
        for (int i = 0; i < cases && failures.Count < 3; i++)
        {
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            var rnd = new Random(FuzzRun.CaseSeed("descriptor " + pipeline, i));
            var (d, p) = Craft(rnd, descriptor, payload);
            long cap = 2 * Declared(d) + (64 << 20);
            if (FuzzRun.Within(() => Decode(d, p), cap) is { } problem)
                failures.Add($"case {i} (descriptor {Convert.ToHexString(d)}, payload {FuzzRun.Keep("descriptor-" + pipeline, i, p, ".bin")}): {problem}");
        }
        Assert.True(failures.Count == 0, $"{pipeline}, OSMIUM_FUZZ_SEED={FuzzRun.Seed}:\n" + string.Join("\n\n", failures));
    }

    /// <summary>The decode memory the descriptor's pipeline declares for its block; 0 when it is not read or not decoded.</summary>
    private static long Declared(byte[] descriptor)
    {
        try
        {
            var d = BlockDescriptor.DeserializeOrStandIn(descriptor, Reg, "block 0");
            long memory = d.NewerVersion is null ? Charged(d) : 0;
            return memory > DecodeBudget ? 0 : memory;
        }
        catch (Exception e) when (e is InvalidDataException or IOException) { return 0; }
    }

    /// <summary>What a reader reserves before decoding the block: the pipeline's decode memory for its largest stage,
    /// plus that stage's input and output (as salvage charges it).</summary>
    private static long Charged(BlockDescriptor d)
    {
        long largest = Math.Max(0, d.InputSizes.Max());
        return d.Spec.DecodeMemory(largest) + 2 * largest;
    }

    /// <summary>Reads and decodes; returns what went wrong, or null.</summary>
    private static string? Decode(byte[] descriptor, byte[] payload)
    {
        try
        {
            var d = BlockDescriptor.DeserializeOrStandIn(descriptor, Reg, "block 0");
            if (d.NewerVersion is not null || Charged(d) > DecodeBudget) return null;
            PipelineExecutor.Decode(d, payload, CodecContext.None);
            return null;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException)
        {
            // CorruptDataException and the reader's other damage reports; the block fails on its own
            return null;
        }
        catch (Exception e) { return FuzzRun.Describe(e); }
    }

    /// <summary>A changed descriptor and payload: stages swapped, added or dropped, sizes and parameters set to edge
    /// values, and byte-level changes on top.</summary>
    private static (byte[] Descriptor, byte[] Payload) Craft(Random rnd, byte[] descriptor, byte[] payload)
    {
        var stages = Read(descriptor);
        int changes = 1 + rnd.Next(3);
        var methods = Reg.All.ToArray();
        for (int c = 0; c < changes; c++)
        {
            int s = rnd.Next(stages.Count);
            switch (rnd.Next(7))
            {
                case 0: stages[s] = stages[s] with { Size = Size(rnd, stages[s].Size) }; break;
                case 1:
                {
                    var m = methods[rnd.Next(methods.Length)];
                    stages[s] = stages[s] with { Id = m.Id, Params = RandomParams(rnd, m) };
                    break;
                }
                case 2:
                {
                    var m = Reg.ById(stages[s].Id);
                    if (m is not null) stages[s] = stages[s] with { Params = RandomParams(rnd, m) };
                    break;
                }
                case 3:
                    if (stages.Count < PipelineSpec.MaxStages)
                    {
                        var filters = Reg.Filters.ToArray();
                        var f = filters[rnd.Next(filters.Length)];
                        stages.Insert(rnd.Next(stages.Count), new Stage(f.Id, Size(rnd, stages[0].Size), RandomParams(rnd, f)));
                    }
                    break;
                case 4: if (stages.Count > 1) stages.RemoveAt(s); break;
                case 5: stages[s] = stages[s] with { Id = rnd.Next(2) == 0 ? rnd.Next(128) : rnd.Next(65536) }; break;
                default: (stages[0], stages[s]) = (stages[s], stages[0]); break;
            }
        }
        var d = Write(stages);
        var p = payload;
        var mutator = new Mutator(rnd, [payload]);
        if (rnd.Next(3) == 0) d = mutator.Mutate(d);
        if (rnd.Next(2) == 0) p = mutator.Mutate(payload);
        return (d, p);
    }

    private static long Size(Random rnd, long near) => rnd.Next(6) switch
    {
        0 => 0,
        1 => near + rnd.Next(-3, 4) is var n && n >= 0 ? n : 0,
        2 => near * (1 + rnd.Next(64)),
        3 => rnd.Next(1 << 24),
        4 => BlockLimits.MaxRawSize - rnd.Next(2),
        _ => 1 + rnd.Next(64),
    };

    private static ParamValues RandomParams(Random rnd, IMethod m)
    {
        var values = new List<(string, long)>();
        foreach (var d in m.Params)
            if (rnd.Next(2) == 0)
                values.Add((d.Name, rnd.Next(4) switch { 0 => d.Min, 1 => d.Max, 2 => d.Default, _ => d.Min + (long)(rnd.NextDouble() * (d.Max - d.Min)) }));
        return ParamValues.Of([.. values]);
    }

    private sealed record Stage(int Id, long Size, ParamValues Params);

    private static List<Stage> Read(byte[] blob)
    {
        var r = new BlobReader(blob);
        int n = r.Int();
        var list = new List<Stage>();
        for (int i = 0; i < n; i++) list.Add(new Stage(r.Int(), r.Long(), ParamValues.Deserialize(r.Bytes())));
        return list;
    }

    private static byte[] Write(List<Stage> stages)
    {
        var w = new BlobWriter().U((ulong)stages.Count);
        foreach (var s in stages) w.U((ulong)s.Id).U((ulong)s.Size).Bytes(s.Params.Serialize());
        return w.ToArray();
    }
}
