using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Osmium.Desktop.Serialization;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Tests.Serialization;

/// <summary>
/// Desktop's part of the parity document, from this (JIT) build: the same on every run, every descriptor in it, and
/// its JSON samples equal to what the reflection-based serializer writes.
/// </summary>
public class DesktopParityTests
{
    private static byte[] Document()
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            DesktopParity.Write(w);
            w.WriteEndObject();
        }
        return buffer.ToArray();
    }

    [Fact]
    public void TheDocumentIsTheSameOnEveryRunAndHoldsEveryDescriptor()
    {
        var first = Document();
        Assert.Equal(first, Document());
        File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, "desktop-parity.json"), first); // the Linux baseline, kept with the test output

        using var doc = JsonDocument.Parse(first);
        var root = doc.RootElement;
        var all = SettingReflector.Describe(new OsmiumSettings());
        Assert.Equal(all.Count, root.GetProperty("descriptorCount").GetInt32());
        Assert.Equal(all.Select(d => d.Key), root.GetProperty("descriptors").EnumerateArray().Select(d => d.GetProperty("key").GetString()));
        Assert.Equal(SettingReflector.Categories(new OsmiumSettings()).Count, root.GetProperty("categories").GetArrayLength());

        var reflection = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        var json = root.GetProperty("desktopJson");
        Assert.Equal(JsonSerializer.Serialize(new OsmiumSettings(), reflection), json.GetProperty("settingsDefault").GetString());
        Assert.Equal(JsonSerializer.Serialize(JsonSerializer.Deserialize<OsmiumSettings>(DesktopParity.SettingsSample, reflection), reflection),
            json.GetProperty("settingsReadAndWritten").GetString());
        // A clone is repaired like a load: the sample's out-of-range CM memory is clamped into its range.
        var normalized = JsonSerializer.Deserialize<OsmiumSettings>(DesktopParity.SettingsSample, reflection)!;
        SettingsNormalizer.Normalize(normalized);
        Assert.Equal(JsonSerializer.Serialize(normalized, reflection), json.GetProperty("settingsCloned").GetString());
    }
}
