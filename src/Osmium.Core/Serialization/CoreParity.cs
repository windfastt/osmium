using System.Globalization;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Osmium.Core.Codecs.Cm;
using Osmium.Core.Container;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;

namespace Osmium.Core.Serialization;

/// <summary>
/// Core's part of the parity document: what the engine writes, computed by whichever build runs it, so that a native
/// build's document can be compared byte for byte with the same machine's JIT build. It holds a sample of every type
/// in Core's compile-time JSON contexts, the rules sample read and written again, the encoded output of every
/// parameter set the golden vectors pin (on inputs from the seeded generator below) and of every other method, the
/// entries of the given archives, and the block list of one Max plan of a fixed folder at two threads.
/// </summary>
internal static class CoreParity
{
    /// <summary>A rules document with comments, trailing commas and characters the default encoder would escape.</summary>
    internal const string RulesSample = """
        {
          // a sample rules document
          "version": 1,
          "rules": [
            {
              "id": "logs", "description": "Logs & dumps <big> 'quoted' + \"double\" — Ünïcødé 日本語 \u0001",
              "priority": 5,
              "match": { "globs": ["*.log", "C++/**/*.h"], "extensions": [".txt"], "minSize": 9223372036854775807, "kinds": ["text"] },
              "actions": { "pipeline": "text+cm(mem=24)", "forbidCodecs": [], "params": { "cm.mem": "24" }, "solid": "group" },
              "origin": { "type": "tuned", "at": "2026-11-01T12:34:56.789Z", "originalSize": 1000, "measuredSize": 900, "note": "tab\there" },
            },
            { "id": "skip", "enabled": false, "match": { "regex": "^a.*\\.bin$", "maxSize": 0 }, "actions": { "exclude": true, "forbidFilters": ["x86"] } },
          ],
        }
        """;

    private static readonly MethodRegistry Reg = MethodRegistry.Default;

    /// <summary>Writes Core's part as properties of the JSON object <paramref name="w"/> is inside.</summary>
    /// <param name="workDir">An empty folder the run may write into (the fixed folder that is planned).</param>
    /// <param name="archives">Archives to decode; each entry's SHA-256 is written.</param>
    internal static async Task WriteAsync(Utf8JsonWriter w, string workDir, IEnumerable<string> archives, CancellationToken ct)
    {
        WriteJson(w);
        // The encoders that made the codec outputs below: two documents compare only within one generation.
        w.WriteString("encoderGeneration", Osmium.Core.Codecs.Native.EncoderGeneration.Active.Id);
        WriteCodecs(w, ct);
        WriteArchives(w, archives);
        await WritePlanAsync(w, workDir, ct);
    }

    // ------------------------------------------------------------------ compile-time JSON

    private static void WriteJson(Utf8JsonWriter w)
    {
        w.WriteStartObject("coreJson");
        var rules = RuleSet.Parse(RulesSample);
        w.WriteString("rules", JsonSerializer.Serialize(rules, CoreRulesJson.Relaxed.RuleSet));
        w.WriteString("rulesReadAndWritten", RuleSet.Parse(rules.ToJson()).ToJson());
        w.WriteString("rulesDefault", JsonSerializer.Serialize(new RuleSet(), CoreRulesJson.Default.RuleSet));
        w.WriteString("planLog", Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(
            new List<string> { "group 0: text, 2 unit(s), 1,234 bytes", "  rule: <logs> & 'x' + é \u0001", "" }, CoreJson.Default.ListString)));
        w.WriteEndObject();
    }

    // ------------------------------------------------------------------ codecs and filters

    private static CmOptions Small(CmModels models) => new() { TableBits = 18, MatchBits = 16, Models = models };

    private static ParamValues P(params (string, long)[] values) => ParamValues.Of(values);

    private static void WriteCodecs(Utf8JsonWriter w, CancellationToken ct)
    {
        w.WriteStartArray("codecs");
        var text = ParityInputs.Text(24 << 10);
        var x86 = ParityInputs.X86(24 << 10);
        var arm64 = ParityInputs.Arm64(6 << 10);
        var bmp = ParityInputs.Bmp();
        var records = ParityInputs.Records(2048);
        var wav = ParityInputs.Pcm(6000, header: true);
        var pcm = ParityInputs.Pcm(6000, header: false);

        void Cm(string name, byte[] input, CmOptions o) => Entry(w, name, input,
            data => CmCodec.Encode(data, o, ct),
            (packed, n) => { var back = new byte[n]; CmCodec.Decode(packed, back, o, ct); return back; });

        void Method(string name, string method, byte[] input, ParamValues? p = null)
        {
            var m = Reg.Get(method);
            var pv = p ?? ParamValues.Empty;
            var ctx = new CodecContext { Token = ct };
            Entry(w, name, input, data => m.Encode(data, pv, ctx), (enc, n) => m.Decode(enc, n, pv, ctx), m.Deterministic);
        }

        // The context-mixing parameter sets the golden vectors pin.
        Cm("cm models=Text on text", text, Small(CmModels.Text));
        Cm("cm models=Binary on x86 code", x86, Small(CmModels.Binary));
        Cm("cm models=Default on arm64 code", arm64, Small(CmModels.Default));
        Cm("cm models=All on a 24-bit image", bmp, Small(CmModels.All));
        Cm("cm models=All|Record stride=12 on 12-byte records", records, Small(CmModels.All | CmModels.Record) with { RecordStride = 12 });
        Cm("cm models=Text limit=60 lr=8 lr2=6 minlen=4 apm=6 on text", text,
            Small(CmModels.Text) with { CounterLimit = 60, MixerRate = 8, FinalMixerRate = 6, MatchMinLen = 4, ApmRate = 6 });
        Cm("cm models=Binary limit=1023 lr=24 lr2=16 minlen=12 apm=9 on 16-bit audio", wav,
            Small(CmModels.Binary) with { CounterLimit = 1023, MixerRate = 24, FinalMixerRate = 16, MatchMinLen = 12, ApmRate = 9 });

        // The method layer's parameter mapping, and a pipeline that switches the record model on.
        Method("cm(mem=20,models=Text) on 20 KiB of text", "cm", text[..(20 << 10)], P(("mem", 20), ("models", (long)CmModels.Text)));
        Pipeline(w, "cm(mem=18,models=4095,stride=12,limit=127,lr=12,lr2=16,minlen=8,apm=6)", records, ct);
        Pipeline(w, "pcm16(offset=44,length=24000,channels=2)+delta(stride=4)+lzma(dict=1M,lc=0,lp=2,pb=2)", wav[..24044], ct);

        // Every filter with the parameter sets the golden vectors pin.
        var geometry = P(("offset", ParityInputs.BmpOffset), ("width", ParityInputs.BmpWidth), ("rows", ParityInputs.BmpHeight), ("bpp", 3),
            ("rowbytes", ParityInputs.BmpRowBytes));
        Method("x86 on x86 code", "x86", x86);
        Method("x86 on dense branch bytes", "x86", ParityInputs.BranchNoise(8 << 10));
        Method("x86v2 on x86 code", "x86v2", x86);
        Method("x86v2 calls=0 on x86 code", "x86v2", ParityInputs.X86(24 << 10, seed: 12), P(("calls", 0)));
        Method("arm64 on arm64 code", "arm64", arm64);
        Method("arm64 on misaligned arm64 code", "arm64", [0xAB, 0xCD, .. ParityInputs.Arm64(2 << 10), 0x97, 0x00, 0x00]);
        Method("text on text", "text", text);
        Method("text on mixed bytes", "text", ParityInputs.HostileText(16 << 10));
        Method("delta default on a 24-bit image", "delta", bmp);
        Method("delta stride=4 on 16-bit audio", "delta", wav, P(("stride", 4)));
        Method("delta stride=12 on records", "delta", records, P(("stride", 12)));
        Method("transpose default on 16-bit audio", "transpose", pcm);
        Method("transpose stride=12 on records", "transpose", records, P(("stride", 12)));
        Method("transpose stride=3 on a 24-bit image", "transpose", bmp, P(("stride", 3)));
        Method("pcm16 default on raw audio", "pcm16", pcm);
        Method("pcm16 offset=44 channels=2 on a WAV", "pcm16", wav, P(("offset", 44), ("length", 6000 * 4), ("channels", 2)));
        Method("pcm16 short region lms=32 split=0 on a WAV", "pcm16", wav, P(("offset", 44), ("length", 6000 * 4 - 6), ("channels", 2), ("lms", 32), ("split", 0)));
        Method("pcm16 channels=1 lms=0 on a WAV", "pcm16", wav, P(("offset", 44), ("length", 6000 * 4), ("channels", 1), ("lms", 0)));
        Method("image default on a 24-bit image", "image", bmp);
        Method("image 101x64 bpp=3 green=1 on a 24-bit image", "image", bmp, geometry);
        Method("image 101x64 bpp=3 green=0 on a 24-bit image", "image", bmp, geometry.With("green", 0));
        Method("image 304x64 bpp=1 on a 24-bit image", "image", bmp,
            P(("offset", ParityInputs.BmpOffset), ("width", ParityInputs.BmpRowBytes), ("rows", ParityInputs.BmpHeight), ("bpp", 1), ("rowbytes", ParityInputs.BmpRowBytes)));

        // One run of every other method with its defaults, on text and on records.
        foreach (var m in Reg.Codecs.Where(m => m.Name != "cm"))
        {
            Method($"{m.Name} default on text", m.Name, text);
            Method($"{m.Name} default on records", m.Name, records);
        }
        w.WriteEndArray();
    }

    /// <param name="deterministic">False for a method whose bytes depend on the platform's native library (deflate,
    /// brotli; <see cref="IMethod.Deterministic"/>): only its round trip is written. The native build links its own copy
    /// of that library, so its bytes may differ from the JIT build's while both decode.</param>
    private static void Entry(Utf8JsonWriter w, string name, byte[] input, Func<byte[], byte[]> encode, Func<byte[], int, byte[]> decode,
        bool deterministic = true)
    {
        w.WriteStartObject();
        w.WriteString("name", name);
        w.WriteNumber("input", input.Length);
        w.WriteString("inputHash", Hash(input));
        try
        {
            var encoded = encode(input);
            if (deterministic)
            {
                w.WriteNumber("encoded", encoded.Length);
                w.WriteString("hash", Hash(encoded));
            }
            else w.WriteBoolean("deterministic", false);
            w.WriteBoolean("roundTrip", decode(encoded, input.Length).AsSpan().SequenceEqual(input));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            w.WriteString("error", e.GetType().Name + ": " + e.Message);
        }
        w.WriteEndObject();
    }

    private static void Pipeline(Utf8JsonWriter w, string text, byte[] input, CancellationToken ct)
    {
        var spec = PipelineSpec.Parse(text, Reg);
        var ctx = new CodecContext { Token = ct };
        w.WriteStartObject();
        w.WriteString("name", spec.ToString());
        w.WriteNumber("input", input.Length);
        w.WriteString("inputHash", Hash(input));
        try
        {
            var (desc, payload) = PipelineExecutor.Encode(spec, input, ctx);
            byte[] descriptor = desc.Serialize();
            w.WriteNumber("encoded", payload.Length);
            w.WriteString("hash", Hash(payload));
            w.WriteString("descriptor", Convert.ToHexString(descriptor));
            var back = PipelineExecutor.Decode(BlockDescriptor.Deserialize(descriptor, Reg), payload, ctx);
            w.WriteBoolean("roundTrip", back.AsSpan().SequenceEqual(input));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            w.WriteString("error", e.GetType().Name + ": " + e.Message);
        }
        w.WriteEndObject();
    }

    private static string Hash(ReadOnlySpan<byte> data) => XxHash3.HashToUInt64(data).ToString("X16", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ archives

    private static void WriteArchives(Utf8JsonWriter w, IEnumerable<string> archives)
    {
        w.WriteStartArray("archives");
        foreach (var path in archives)
        {
            w.WriteStartObject();
            w.WriteString("file", Path.GetFileName(path));
            try
            {
                using var reader = OsaReader.Open(path);
                var blocks = new Dictionary<int, byte[]>();
                w.WriteStartArray("entries");
                foreach (var e in reader.Entries)
                {
                    w.WriteStartObject();
                    w.WriteString("path", e.Path);
                    w.WriteString("kind", e.Kind.ToString());
                    w.WriteNumber("size", e.Size);
                    if (!e.IsDirectory)
                    {
                        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        foreach (var s in e.Segments)
                        {
                            if (!blocks.TryGetValue(s.Frame, out var block)) blocks[s.Frame] = block = reader.ReadBlock(s.Frame);
                            sha.AppendData(block, checked((int)s.Offset), checked((int)s.Length));
                        }
                        w.WriteString("sha256", Convert.ToHexString(sha.GetHashAndReset()));
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException
                or PasswordRequiredException or WrongPasswordException)
            {
                w.WriteString("error", e.GetType().Name + ": " + e.Message);
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    // ------------------------------------------------------------------ one Max plan

    private static async Task WritePlanAsync(Utf8JsonWriter w, string workDir, CancellationToken ct)
    {
        string root = Path.Combine(workDir, "plan");
        foreach (var (name, data) in ParityInputs.Folder())
        {
            string path = Path.Combine([root, .. name.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, data, ct);
        }
        var plan = await new Planner(new PlanOptions
        {
            Profile = Profile.Max, Rules = RuleSet.BuiltIn(), Threads = 2, MemoryBudget = 1L << 30,
        }).BuildAsync(Scanner.Scan([root], ct: ct), ct);

        w.WriteStartObject("plan");
        w.WriteString("profile", plan.Profile.Name);
        w.WriteStartArray("files");
        foreach (var f in plan.Files)
        {
            w.WriteStartObject();
            w.WriteString("path", f.Src.RelPath);
            w.WriteNumber("size", f.Src.Size);
            w.WriteString("class", f.Class.ToString());
            w.WriteNumber("group", f.Group);
            w.WriteNumber("duplicateOf", f.DuplicateOf);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("groups");
        foreach (var g in plan.Groups)
        {
            w.WriteStartObject();
            w.WriteNumber("id", g.Id);
            w.WriteString("class", g.Class.ToString());
            w.WriteNumber("size", g.Size);
            w.WriteString("spec", g.Spec?.ToString());
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("blocks");
        foreach (var b in plan.Blocks)
        {
            w.WriteStartObject();
            w.WriteNumber("id", b.Id);
            w.WriteNumber("group", b.Group);
            w.WriteNumber("rawSize", b.RawSize);
            w.WriteStartArray("parts");
            foreach (var p in b.Parts)
                w.WriteStringValue(string.Create(CultureInfo.InvariantCulture,
                    $"{plan.Files[plan.Units[p.Unit].File].Src.RelPath}@{plan.Units[p.Unit].Offset + p.UnitOffset}+{p.Length}->{p.BlockOffset}"));
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }
}

/// <summary>
/// Deterministic inputs for the parity document (SplitMix64 and integer arithmetic only, so they are the same on every
/// platform and in every build).
/// </summary>
internal static class ParityInputs
{
    public const int BmpWidth = 101, BmpHeight = 64, BmpRowBytes = 304, BmpOffset = 54;

    private sealed class Rng(ulong seed)
    {
        private ulong _s = seed;

        public ulong Next()
        {
            ulong z = _s += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        public int Below(int n) => (int)(Next() % (ulong)n);
    }

    private static readonly string[] Words =
    [
        "the", "of", "and", "to", "in", "is", "osmium", "archive", "block", "filter", "model", "context", "mixing",
        "compress", "data", "table", "record", "stream", "value", "order", "match", "word", "line", "file", "size",
    ];

    public static byte[] Text(int bytes, ulong seed = 1)
    {
        var rng = new Rng(seed);
        var sb = new StringBuilder(bytes + 64);
        int line = 1;
        while (sb.Length < bytes)
        {
            sb.Append(line++).Append(". ");
            int words = 4 + rng.Below(10);
            for (int i = 0; i < words; i++)
            {
                string word = Words[rng.Below(Words.Length)];
                if (i == 0) word = char.ToUpperInvariant(word[0]) + word[1..];
                else if (rng.Below(20) == 0) word = word.ToUpperInvariant();
                else if (rng.Below(15) == 0) word = rng.Below(100000).ToString(CultureInfo.InvariantCulture);
                sb.Append(word).Append(i == words - 1 ? ".\n" : " ");
            }
        }
        return Encoding.ASCII.GetBytes(sb.ToString(0, bytes));
    }

    public static byte[] HostileText(int bytes, ulong seed = 8)
    {
        var rng = new Rng(seed);
        var data = new byte[bytes];
        for (int i = 0; i < bytes; i++)
            data[i] = rng.Below(10) switch
            {
                0 => (byte)rng.Below(32),
                1 => (byte)(0x80 + rng.Below(0x40)),
                2 => (byte)('A' + rng.Below(26)),
                _ => (byte)('a' + rng.Below(26)),
            };
        return data;
    }

    public static byte[] X86(int bytes, ulong seed = 2)
    {
        var rng = new Rng(seed);
        var data = new byte[bytes];
        int i = 0;
        while (i < bytes)
        {
            switch (rng.Below(6))
            {
                case 0 when i + 5 <= bytes: // CALL rel32 to one of a few targets
                    data[i] = 0xE8;
                    BitConverter.TryWriteBytes(data.AsSpan(i + 1), 0x1000 * (1 + rng.Below(16)) - i);
                    i += 5;
                    break;
                case 1 when i + 5 <= bytes:
                    data[i] = 0xE9;
                    BitConverter.TryWriteBytes(data.AsSpan(i + 1), rng.Below(4096) - 2048);
                    i += 5;
                    break;
                case 2 when i + 3 <= bytes: // mov reg, [reg+disp8]
                    data[i] = 0x8B; data[i + 1] = (byte)(0x40 + rng.Below(64)); data[i + 2] = (byte)(rng.Below(16) * 8);
                    i += 3;
                    break;
                default:
                    data[i++] = rng.Below(4) switch { 0 => 0x55, 1 => 0xC3, 2 => 0x90, _ => (byte)rng.Below(256) };
                    break;
            }
        }
        return data;
    }

    public static byte[] BranchNoise(int bytes, ulong seed = 9)
    {
        var rng = new Rng(seed);
        byte[] choices = [0xE8, 0xE9, 0x00, 0xFF];
        var data = new byte[bytes];
        for (int i = 0; i < bytes; i++) data[i] = choices[rng.Below(4)];
        return data;
    }

    public static byte[] Arm64(int words, ulong seed = 6)
    {
        var rng = new Rng(seed);
        var data = new byte[words * 4];
        for (int i = 0; i < words; i++)
        {
            uint word = rng.Below(4) == 0
                ? 0x94000000u | (uint)((0x400 * (1 + rng.Below(32)) - i) & 0x03FFFFFF) // BL to one of a few targets
                : (uint)rng.Next();
            BitConverter.TryWriteBytes(data.AsSpan(i * 4), word);
        }
        return data;
    }

    public static byte[] Records(int count, ulong seed = 3)
    {
        var rng = new Rng(seed);
        var data = new byte[count * 12];
        int value = 1000;
        for (int i = 0; i < count; i++)
        {
            value += rng.Below(21) - 10;
            BitConverter.TryWriteBytes(data.AsSpan(i * 12), i);
            BitConverter.TryWriteBytes(data.AsSpan(i * 12 + 4), value);
            BitConverter.TryWriteBytes(data.AsSpan(i * 12 + 8), rng.Below(256));
        }
        return data;
    }

    public static byte[] Pcm(int frames, bool header, ulong seed = 4)
    {
        var rng = new Rng(seed);
        int offset = header ? 44 : 0;
        var data = new byte[offset + frames * 4];
        if (header)
        {
            Encoding.ASCII.GetBytes("RIFF").CopyTo(data, 0);
            BitConverter.TryWriteBytes(data.AsSpan(4), data.Length - 8);
            Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(data, 8);
            BitConverter.TryWriteBytes(data.AsSpan(16), 16);
            BitConverter.TryWriteBytes(data.AsSpan(20), (short)1);
            BitConverter.TryWriteBytes(data.AsSpan(22), (short)2);
            BitConverter.TryWriteBytes(data.AsSpan(24), 44100);
            BitConverter.TryWriteBytes(data.AsSpan(28), 44100 * 4);
            BitConverter.TryWriteBytes(data.AsSpan(32), (short)4);
            BitConverter.TryWriteBytes(data.AsSpan(34), (short)16);
            Encoding.ASCII.GetBytes("data").CopyTo(data, 36);
            BitConverter.TryWriteBytes(data.AsSpan(40), frames * 4);
        }
        for (int i = 0; i < frames; i++)
        {
            int phase = i * 37 % 1024 - 512; // a triangle-ish parabola per period, plus a little noise
            int left = 20000 - phase * phase * 20000 / (512 * 512) * 2 + rng.Below(64) - 32;
            int right = left / 2 + rng.Below(64) - 32;
            BitConverter.TryWriteBytes(data.AsSpan(offset + i * 4), (short)Math.Clamp(left, short.MinValue, short.MaxValue));
            BitConverter.TryWriteBytes(data.AsSpan(offset + i * 4 + 2), (short)Math.Clamp(right, short.MinValue, short.MaxValue));
        }
        return data;
    }

    public static byte[] Bmp(ulong seed = 5)
    {
        var rng = new Rng(seed);
        var data = new byte[BmpOffset + BmpRowBytes * BmpHeight];
        data[0] = (byte)'B'; data[1] = (byte)'M';
        BitConverter.TryWriteBytes(data.AsSpan(2), data.Length);
        BitConverter.TryWriteBytes(data.AsSpan(10), BmpOffset);
        BitConverter.TryWriteBytes(data.AsSpan(14), 40);
        BitConverter.TryWriteBytes(data.AsSpan(18), BmpWidth);
        BitConverter.TryWriteBytes(data.AsSpan(22), BmpHeight);
        BitConverter.TryWriteBytes(data.AsSpan(26), (short)1);
        BitConverter.TryWriteBytes(data.AsSpan(28), (short)24);
        BitConverter.TryWriteBytes(data.AsSpan(34), BmpRowBytes * BmpHeight);
        for (int y = 0; y < BmpHeight; y++)
            for (int x = 0; x < BmpWidth; x++)
            {
                int p = BmpOffset + y * BmpRowBytes + x * 3;
                data[p] = (byte)(x * 2 + rng.Below(8));
                data[p + 1] = (byte)(y * 3 + x + rng.Below(8));
                data[p + 2] = (byte)(255 - y * 2 + rng.Below(8));
            }
        return data;
    }

    /// <summary>The fixed folder that is planned: one file of each kind the planner treats differently, and a duplicate.</summary>
    public static IEnumerable<(string Name, byte[] Data)> Folder()
    {
        var text = Text(96 << 10, seed: 21);
        yield return ("docs/notes.txt", text);
        yield return ("docs/copy of notes.txt", text);
        yield return ("docs/readme.md", Text(12 << 10, seed: 22));
        yield return ("bin/tool.exe", [.. "MZ"u8, .. X86(64 << 10, seed: 23)]);
        yield return ("media/gradient.bmp", Bmp(seed: 24));
        yield return ("media/tone.wav", Pcm(16000, header: true, seed: 25));
        yield return ("data/records.bin", Records(8192, seed: 26));
        yield return ("data/noise.bin", HostileText(8 << 10, seed: 27));
        yield return ("empty.txt", []);
    }
}
