using System.Text.Json.Serialization;

namespace Osmium.Desktop.Archives;

/// <summary>A temporary session's record (session.json): every file it handed out, as it was when handed out.</summary>
public sealed record SessionRecord
{
    public int Version { get; init; } = 1;
    public List<SessionFile> Files { get; init; } = [];
}

/// <summary>
/// One file a session handed out (opened in a program, dragged, copied).
/// </summary>
/// <param name="Path">Relative to the session folder, with the platform's separator ("op-3\report.txt").</param>
/// <param name="Size">Its length when it was handed out.</param>
/// <param name="LastWriteUtc">Its last write time when it was handed out.</param>
/// <param name="Archive">The file name of the archive it came from (for the kept folder's name and the messages).</param>
/// <param name="Encrypted">It came from an encrypted archive, so this decrypted copy is not protected.</param>
/// <param name="Kept">It could not be moved to the kept folder (still open in its program); tried again next time.</param>
public sealed record SessionFile(string Path, long Size, DateTime LastWriteUtc, string Archive, bool Encrypted, bool Kept = false);

/// <summary>Compile-time JSON metadata for the archive browser's files (no reflection, so a native build keeps every
/// property).</summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SessionRecord))]
internal sealed partial class ArchivesJson : JsonSerializerContext;
