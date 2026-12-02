using System.Text.Json;
using System.Text.Json.Serialization;
using Osmium.Desktop.Ipc;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Serialization;

/// <summary>
/// Compile-time JSON metadata for the types Desktop writes with the serializer's default options: the job history.
/// Generated code needs no reflection, so it works the same in a native build. One context per set of options.
/// </summary>
[JsonSerializable(typeof(List<JobManager.HistoryEntry>))]
internal sealed partial class DesktopJson : JsonSerializerContext;

/// <summary>
/// settings.json: indented, camelCase, enums by name (any case, or a number, on reading), comments and trailing commas
/// accepted.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(OsmiumSettings))]
internal sealed partial class DesktopSettingsJson : JsonSerializerContext;

/// <summary>The pipe messages between Osmium's instances: the serializer's web defaults.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(IpcMessage))]
internal sealed partial class DesktopIpcJson : JsonSerializerContext;
