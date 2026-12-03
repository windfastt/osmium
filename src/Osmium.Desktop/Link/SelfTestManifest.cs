using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Osmium.Desktop.Link;

/// <summary>
/// The self-test's <c>manifest.json</c> (<c>manifest-dark.json</c> for the dark run) in the format the screenshot
/// tooling reads: the theme, Osmium's version, the engine fingerprint, and each PNG with its size, theme and caption.
/// Both processes write it: the window's harness for its steps, the tray process for the steps after the hand-over.
/// </summary>
public static class SelfTestManifest
{
    /// <summary>One screenshot: file name, pixel size, "light" or "dark", and its caption.</summary>
    public sealed record Shot(
        [property: JsonPropertyName("file")] string File,
        [property: JsonPropertyName("width")] int Width,
        [property: JsonPropertyName("height")] int Height,
        [property: JsonPropertyName("theme")] string Theme,
        [property: JsonPropertyName("caption")] string Caption);

    internal sealed record Document(
        [property: JsonPropertyName("theme")] string Theme,
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("engine")] string Engine,
        [property: JsonPropertyName("screenshots")] IReadOnlyList<Shot> Screenshots);

    private static readonly ManifestJson Json = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    /// <summary>The manifest's text, ending with a line feed.</summary>
    public static string Format(string theme, string? version, string engine, IReadOnlyList<Shot> shots) =>
        JsonSerializer.Serialize(new Document(theme, version, engine, shots), Json.Document) + "\n";

    /// <summary>Writes the manifest to <paramref name="path"/>.</summary>
    public static void Write(string path, string theme, string? version, string engine, IReadOnlyList<Shot> shots) =>
        File.WriteAllText(path, Format(theme, version, engine, shots));
}
