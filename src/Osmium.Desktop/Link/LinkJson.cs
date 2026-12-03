using System.Text.Json.Serialization;

namespace Osmium.Desktop.Link;

/// <summary>Compile-time JSON metadata for the link's messages (camelCase, enums by name), so both native executables
/// read and write them without reflection.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(LinkMessage))]
internal sealed partial class LinkJson : JsonSerializerContext;

/// <summary>The self-test's <c>manifest.json</c> in today's format (indented, readable characters).</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(SelfTestManifest.Document))]
internal sealed partial class ManifestJson : JsonSerializerContext;
