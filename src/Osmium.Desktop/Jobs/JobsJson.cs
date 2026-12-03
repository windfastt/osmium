using System.Text.Json.Serialization;

namespace Osmium.Desktop.Jobs;

/// <summary>Compile-time JSON metadata for the jobs' own files (staging.json), with the serializer's default options:
/// generated code needs no reflection, so it works the same in a native build.</summary>
[JsonSerializable(typeof(List<StagingRecord>))]
internal sealed partial class JobsJson : JsonSerializerContext;
