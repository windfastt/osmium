using System.Security.Cryptography;
using Osmium.Core.Archives;

namespace Osmium.Desktop.Jobs;

/// <summary>Where Extract here puts what it wrote into its staging folder.</summary>
public enum ExtractTargetKind
{
    /// <summary>Exactly one top-level item: it moves up into the destination.</summary>
    MoveUp,
    /// <summary>Several top-level items, or none: the staging folder is renamed to the archive's name.</summary>
    RenameFolder,
}

/// <summary>The decision: what moves (a top-level item's name, or the staging folder itself) and its final path.</summary>
/// <param name="Renamed">The final name is not the item's own: something of that name was already there.</param>
public sealed record ExtractTargetDecision(ExtractTargetKind Kind, string? Item, string Target, bool Renamed);

/// <summary>
/// Extract here never scatters files and never merges into an existing folder: the job extracts into a visible staging
/// folder inside the destination, then one top-level item moves up, or the staging folder takes the archive's name,
/// made unique. <see cref="Decide"/> is the pure decision; <see cref="Finish"/> carries it out.
/// </summary>
public static class ExtractTarget
{
    /// <summary>The staging folders' names: this prefix and six lowercase hex digits.</summary>
    public const string StagingPrefix = ".osmium-extract-";

    /// <summary>A new staging folder name, ".osmium-extract-" and six random hex digits.</summary>
    public static string NewStagingName() => StagingPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));

    /// <summary>Whether <paramref name="name"/> is a staging folder's name (exactly the prefix and six hex digits).</summary>
    public static bool IsStagingName(string name) =>
        name.Length == StagingPrefix.Length + 6 && name.StartsWith(StagingPrefix, StringComparison.Ordinal)
        && name[StagingPrefix.Length..].All(char.IsAsciiHexDigit);

    /// <summary>
    /// Decides from the staging folder's top-level items (<paramref name="topLevel"/>: name and whether it is a folder)
    /// where the result goes in <paramref name="destination"/>. <paramref name="exists"/> says whether a path is taken.
    /// </summary>
    public static ExtractTargetDecision Decide(IReadOnlyList<(string Name, bool IsFolder)> topLevel, string destination, string archive, Func<string, bool> exists)
    {
        if (topLevel.Count == 1)
        {
            var (name, isFolder) = topLevel[0];
            string target = Unique(destination, name, isFolder, exists);
            return new(ExtractTargetKind.MoveUp, name, target, !string.Equals(Path.GetFileName(target), name, StringComparison.Ordinal));
        }
        string stem = ArchiveSources.StemOf(archive);
        string folder = Unique(destination, stem, isFolder: true, exists);
        return new(ExtractTargetKind.RenameFolder, null, folder, !string.Equals(Path.GetFileName(folder), stem, StringComparison.Ordinal));
    }

    /// <summary>"name", else "name (2)", "name (3)"… (for a file the number goes before its extension).</summary>
    public static string Unique(string folder, string name, bool isFolder, Func<string, bool> exists)
    {
        string first = Path.Combine(folder, name);
        if (!exists(first)) return first;
        string stem = isFolder ? name : Path.GetFileNameWithoutExtension(name), ext = isFolder ? "" : Path.GetExtension(name);
        if (stem.Length == 0) { stem = name; ext = ""; } // ".gitignore" keeps its whole name before the number
        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!exists(candidate)) return candidate;
        }
    }

    /// <summary>Taken by a file, a folder or a link of that name.</summary>
    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    /// <summary>
    /// Moves what <paramref name="staging"/> holds to its place in <paramref name="destination"/> (see
    /// <see cref="Decide"/>) and returns the final path. Never replaces or merges: when a name is taken meanwhile, the
    /// next free one is used. Throws <see cref="IOException"/> when nothing could be moved; the files then stay in the
    /// staging folder.
    /// </summary>
    public static ExtractTargetDecision Finish(string staging, string destination, string archive)
    {
        var dir = new DirectoryInfo(staging);
        var top = dir.EnumerateFileSystemInfos().Select(i => (i.Name, i is DirectoryInfo && i.LinkTarget is null)).ToList();
        for (int attempt = 0; ; attempt++)
        {
            var d = Decide(top, destination, archive, Exists);
            try
            {
                if (d.Kind == ExtractTargetKind.MoveUp)
                {
                    string source = Path.Combine(staging, d.Item!);
                    if (Directory.Exists(source) && new DirectoryInfo(source).LinkTarget is null) Directory.Move(source, d.Target);
                    else File.Move(source, d.Target, overwrite: false);
                    Directory.Delete(staging); // empty now; never recursive
                }
                else Directory.Move(staging, d.Target);
                return d;
            }
            catch (IOException) when (attempt < 5 && Exists(d.Target)) { } // taken meanwhile: the next free name
        }
    }
}
