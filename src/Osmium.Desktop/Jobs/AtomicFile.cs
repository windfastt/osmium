namespace Osmium.Desktop.Jobs;

/// <summary>Writes a file so that a crash or power loss leaves either the old file or the new one, never a torn one
/// (<see cref="Core.IO.AtomicFile"/>).</summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string text) => Core.IO.AtomicFile.WriteAllText(path, text);
}
