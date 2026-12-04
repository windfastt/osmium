using Osmium.Core.IO;

namespace Osmium.Core.Planning;

public sealed record SourceFile(string FullPath, string RelPath, long Size, DateTime ModifiedUtc, DateTime CreatedUtc, FileAttributes Attributes)
{
    /// <summary>The file's id (device and inode) when the scan could learn it without opening the file, as on Linux: a
    /// later read checks that it opened this same file.</summary>
    internal UInt128? FileId { get; init; }
}
public sealed record SourceDir(string FullPath, string RelPath, DateTime ModifiedUtc, DateTime CreatedUtc, FileAttributes Attributes);

public sealed record ScanOptions
{
    public bool IncludeHidden { get; init; } = true;
    public bool IncludeSystem { get; init; }
    /// <summary>Cloud placeholders (OneDrive "online-only") would be downloaded in full if read.</summary>
    public bool IncludeCloudPlaceholders { get; init; }
    /// <summary>Paths to exclude (archive-relative globs).</summary>
    public IReadOnlyList<string> Excludes { get; init; } = [];
}

public sealed record ScanResult(List<SourceFile> Files, List<SourceDir> Dirs, List<string> Skipped);

/// <summary>Enumerates inputs into archive-relative paths. Never follows reparse points (junction cycles).</summary>
public static class Scanner
{
    private const FileAttributes RecallOnOpen = (FileAttributes)0x40000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;

    public static ScanResult Scan(IEnumerable<string> inputs, ScanOptions? options = null, CancellationToken ct = default)
    {
        options ??= new ScanOptions();
        var files = new List<SourceFile>();
        var dirs = new List<SourceDir>();
        var skipped = new List<string>();
        var usedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludes = options.Excludes.Select(Glob.ToRegex).ToList();

        foreach (var input in inputs)
        {
            var full = Path.GetFullPath(input.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string rootName = Path.GetFileName(full);
            if (string.IsNullOrEmpty(rootName)) rootName = "root";
            // As for the names below it: two such names that differ would still be stored as one.
            if (HasUnpairedSurrogate(rootName)) { skipped.Add($"{full}: its name is not valid Unicode, left out"); continue; }
            string unique = rootName;
            for (int i = 2; !usedRoots.Add(unique); i++) unique = $"{rootName} ({i})";

            if (File.Exists(full))
            {
                var fi = new FileInfo(full);
                if (Accept(fi, unique, out var id)) files.Add(ToSource(fi, unique, id));
            }
            else if (Directory.Exists(full))
            {
                var di = new DirectoryInfo(full);
                dirs.Add(new SourceDir(di.FullName, unique, di.LastWriteTimeUtc, di.CreationTimeUtc, di.Attributes));
                Walk(di, unique);
            }
            else skipped.Add($"{input}: not found");
        }

        files.Sort((a, b) => string.CompareOrdinal(a.RelPath, b.RelPath));
        dirs.Sort((a, b) => string.CompareOrdinal(a.RelPath, b.RelPath));
        return new ScanResult(files, dirs, skipped);

        // Depth first in listing order, as a recursive walk would go, but with a stack of its own: a tree thousands of
        // folders deep cannot overflow the thread's stack.
        void Walk(DirectoryInfo top, string topRel)
        {
            var stack = new Stack<(IEnumerator<FileSystemInfo> Children, string Rel)>();
            Enter(top, topRel);
            while (stack.Count > 0)
            {
                var (children, rel) = stack.Peek();
                if (!children.MoveNext()) { stack.Pop(); continue; }
                var c = children.Current;
                string childRel = rel + "/" + c.Name;
                if (HasUnpairedSurrogate(c.Name)) { skipped.Add($"{c.FullName}: its name is not valid Unicode, left out"); continue; }
                if (c is DirectoryInfo d)
                {
                    if (FileStat.IsLink(d.FullName, d.Attributes)) { skipped.Add($"{d.FullName}: junction/symlink not followed"); continue; }
                    if (!AcceptAttrs(d.Attributes, childRel, d.FullName)) continue;
                    dirs.Add(new SourceDir(d.FullName, childRel, d.LastWriteTimeUtc, d.CreationTimeUtc, d.Attributes));
                    Enter(d, childRel);
                }
                else if (c is FileInfo f && Accept(f, childRel, out var id)) files.Add(ToSource(f, childRel, id));
            }

            void Enter(DirectoryInfo dir, string rel)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var list = dir.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 }).ToList();
                    stack.Push((list.GetEnumerator(), rel));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { skipped.Add($"{dir.FullName}: {e.Message}"); }
            }
        }

        bool Accept(FileInfo f, string rel, out UInt128? id)
        {
            id = null;
            if (FileStat.IsLink(f.FullName, f.Attributes)) { skipped.Add($"{f.FullName}: symbolic link skipped"); return false; }
            if (!AcceptAttrs(f.Attributes, rel, f.FullName)) return false;
            // A pipe could keep a read waiting for ever, and a device could feed it without end.
            (string? notRegular, id) = SourceIdentity.Look(f.FullName);
            if (notRegular is null) return true;
            skipped.Add($"{f.FullName}: not a regular file ({notRegular}), left out");
            return false;
        }

        bool AcceptAttrs(FileAttributes a, string rel, string fullName)
        {
            if (!options.IncludeHidden && (a & FileAttributes.Hidden) != 0) return false;
            if (!options.IncludeSystem && (a & FileAttributes.System) != 0 && OperatingSystem.IsWindows()) return false;
            if (!options.IncludeCloudPlaceholders && (a & (FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess)) != 0)
            {
                skipped.Add($"{fullName}: cloud placeholder (not downloaded)");
                return false;
            }
            foreach (var rx in excludes)
                if (Glob.IsMatch(rx, rel)) return false;
            return true;
        }
    }

    private static SourceFile ToSource(FileInfo f, string rel, UInt128? id)
    {
        // On Windows a folder listing keeps each hard link's own copy of the size and times, which goes stale when the
        // file is changed through another link; every later read compares with what the scan took, so take them from
        // the file itself.
        if (OperatingSystem.IsWindows()) f.Refresh();
        return new(f.FullName, rel, f.Length, f.LastWriteTimeUtc, f.CreationTimeUtc, f.Attributes) { FileId = id };
    }

    /// <summary>Whether <paramref name="name"/> holds half of a surrogate pair alone: such a name cannot be written as
    /// UTF-8 and would come back as another name.</summary>
    internal static bool HasUnpairedSurrogate(string name)
    {
        for (int i = 0; i < name.Length; i++)
        {
            if (char.IsHighSurrogate(name[i]) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1])) i++;
            else if (char.IsSurrogate(name[i])) return true;
        }
        return false;
    }
}
