using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Osmium.Core.Planning;

namespace Osmium.Core.Serialization;

/// <summary>
/// Compile-time JSON metadata for the types Core writes with the serializer's default options: the plan log stored in
/// archives. Generated code needs no reflection, so it works the same in a native build.
/// </summary>
[JsonSerializable(typeof(List<string>))]
internal sealed partial class CoreJson : JsonSerializerContext;

/// <summary>
/// rules.json: indented, camelCase, nulls left out, comments and trailing commas accepted, unknown members refused.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(RuleSet))]
internal sealed partial class CoreRulesJson : JsonSerializerContext
{
    /// <summary>
    /// The options rules.json is read and written with. rules.json is a file people edit: keep '&amp;', '&lt;', '+',
    /// quotes in globs and non-ASCII names readable instead of writing \u-style escapes (it is never embedded in HTML).
    /// The attribute cannot name an encoder, so this instance is built from options that do.
    /// </summary>
    internal static CoreRulesJson Relaxed { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
