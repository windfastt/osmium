using System.Security.Cryptography;
using System.Text.Json;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using Osmium.Core.Serialization;

namespace Osmium.Core.Tests.Serialization;

/// <summary>
/// Core's part of the parity document, from this (JIT) build: it is the same on every run, every encoded output
/// decodes back, every method and filter is in it, and an archive's entries carry the hash of their content. The native
/// builds write the same document and compare it with this build's on the same machine.
/// </summary>
public class CoreParityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<byte[]> Document(string workDir, IEnumerable<string> archives)
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            await CoreParity.WriteAsync(w, workDir, archives, Ct);
            w.WriteEndObject();
        }
        return buffer.ToArray();
    }

    [Fact]
    public async Task TheDocumentIsTheSameOnEveryRunAndEveryOutputDecodes()
    {
        using var t = new TempDir();
        string input = t.Sub("input"), archive = t.Sub("sample.osa");
        Directory.CreateDirectory(Path.Combine(input, "sub"));
        File.WriteAllBytes(Path.Combine(input, "a.txt"), ParityInputs.Text(40 << 10));
        File.WriteAllBytes(Path.Combine(input, "sub", "records.bin"), ParityInputs.Records(1000));
        File.WriteAllBytes(Path.Combine(input, "sub", "empty.bin"), []);
        var plan = await new Planner(new PlanOptions { Profile = Profile.Balanced, MemoryBudget = 1L << 30, Threads = 2 }).BuildAsync(Scanner.Scan([input], ct: Ct), Ct);
        await ArchiveBuilder.BuildAsync(plan, new BuildOptions { OutputPath = archive, MemoryBudget = 1L << 30 }, Ct);

        Directory.CreateDirectory(t.Sub("one"));
        Directory.CreateDirectory(t.Sub("two"));
        var first = await Document(t.Sub("one"), [archive]);
        var second = await Document(t.Sub("two"), [archive]);
        Assert.Equal(first, second);
        File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, "core-parity.json"), first); // the Linux baseline, kept with the test output

        using var doc = JsonDocument.Parse(first);
        var root = doc.RootElement;
        Assert.Equal(Osmium.Core.Codecs.Native.EncoderGeneration.Active.Id, root.GetProperty("encoderGeneration").GetString());
        var codecs = root.GetProperty("codecs").EnumerateArray().ToList();
        Assert.All(codecs, c =>
        {
            Assert.False(c.TryGetProperty("error", out var e), e.ToString());
            Assert.True(c.GetProperty("roundTrip").GetBoolean(), c.GetProperty("name").GetString());
        });
        var names = codecs.Select(c => c.GetProperty("name").GetString()!).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
        foreach (var m in MethodRegistry.Default.Filters)
            Assert.True(names.Count(n => n.StartsWith(m.Name + " ", StringComparison.Ordinal)) >= 2, $"filter '{m.Name}' needs two entries");
        foreach (var m in MethodRegistry.Default.Codecs)
            Assert.Contains(names, n => n.StartsWith(m.Name + " ", StringComparison.Ordinal) || n.StartsWith(m.Name + "(", StringComparison.Ordinal));
        Assert.Equal(7, names.Count(n => n.StartsWith("cm models=", StringComparison.Ordinal)));

        var entries = root.GetProperty("archives").EnumerateArray().Single().GetProperty("entries").EnumerateArray().ToList();
        var text = entries.Single(e => e.GetProperty("path").GetString() == "input/a.txt");
        Assert.Equal(Convert.ToHexString(SHA256.HashData(ParityInputs.Text(40 << 10))), text.GetProperty("sha256").GetString());
        Assert.Equal(Convert.ToHexString(SHA256.HashData([])), entries.Single(e => e.GetProperty("path").GetString() == "input/sub/empty.bin").GetProperty("sha256").GetString());

        var planned = root.GetProperty("plan");
        Assert.Equal("max", planned.GetProperty("profile").GetString());
        Assert.NotEmpty(planned.GetProperty("blocks").EnumerateArray());
        Assert.Equal(ParityInputs.Folder().Count(), planned.GetProperty("files").GetArrayLength());

        var json = root.GetProperty("coreJson");
        Assert.Equal(json.GetProperty("rules").GetString(), json.GetProperty("rulesReadAndWritten").GetString());
    }
}
