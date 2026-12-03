using Osmium.Core.Archives;

namespace Osmium.Desktop.Archives;

/// <summary>Where an archive extracts by default: a folder named after it, next to it, made unique.</summary>
public static class ExtractDestination
{
    /// <summary>
    /// <c>&lt;archive's folder&gt;\&lt;stem&gt;&lt;suffix&gt;</c>, with " (2)", " (3)"… added while a file or folder of that
    /// name exists. The stem comes from <see cref="ArchiveSources.StemOf"/>, which never returns a reserved or unsafe
    /// name ("a.tar.gz" → "a", "CON.zip" → "_CON.zip files").
    /// </summary>
    public static string For(string archive, string suffix = "")
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(archive)) ?? Path.GetFullPath(".");
        return Unique(folder, ArchiveSources.StemOf(archive) + suffix);
    }

    /// <summary><paramref name="name"/> inside <paramref name="folder"/>, numbered when it exists.</summary>
    public static string Unique(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        for (int n = 2; File.Exists(path) || Directory.Exists(path); n++)
            path = Path.Combine(folder, $"{name} ({n})");
        return path;
    }
}
