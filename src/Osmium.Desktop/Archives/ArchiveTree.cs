using Osmium.Core.Archives;

namespace Osmium.Desktop.Archives;

/// <summary>
/// One folder of an <see cref="ArchiveTree"/>: its name, its folders and files, and totals over everything below it.
/// A folder exists because an entry names it (a directory entry) or because a file lies below it (implicit).
/// </summary>
public sealed class ArchiveFolder
{
    internal readonly List<ArchiveFolder> FolderList = [];
    internal readonly List<ArchiveItem> FileList = [];
    internal Dictionary<string, ArchiveFolder>? ByName;

    internal ArchiveFolder(string name, string path, ArchiveFolder? parent, bool isUnsafe = false)
    {
        Name = name;
        Path = path;
        Parent = parent;
        IsUnsafe = isUnsafe;
        Depth = parent is null ? 0 : parent.Depth + 1;
    }

    /// <summary>The folder's own name as stored (case kept); "" for the root.</summary>
    public string Name { get; }
    /// <summary>The normalised path from the root ("docs/img"); "" for the root.</summary>
    public string Path { get; }
    public ArchiveFolder? Parent { get; }
    public int Depth { get; }
    /// <summary>The pseudo-folder "Names Osmium will not extract".</summary>
    public bool IsUnsafe { get; }
    /// <summary>The directory entries that name this folder (none for an implicit folder; two when stored twice).</summary>
    public List<ArchiveItem> Entries { get; } = [];

    public IReadOnlyList<ArchiveFolder> Folders => FolderList;
    /// <summary>The files directly in this folder, in archive order (links and special entries included).</summary>
    public IReadOnlyList<ArchiveItem> Files => FileList;

    /// <summary>Files below this folder, at any depth.</summary>
    public long FileCount { get; internal set; }
    /// <summary>Folders below this folder, at any depth.</summary>
    public long FolderCount { get; internal set; }
    /// <summary>The total size of every file below; null when any of them has no size.</summary>
    public long? TotalSize { get; internal set; }
    /// <summary>The latest modification time below (folder rows show it); null when none is stored.</summary>
    public DateTime? ModifiedUtc { get; internal set; }

    public bool HasFolders => FolderList.Count > 0;

    /// <summary>The folders from the root's first child down to this one.</summary>
    public IReadOnlyList<ArchiveFolder> Chain()
    {
        var chain = new List<ArchiveFolder>(Depth);
        for (var f = this; f.Parent is not null; f = f.Parent) chain.Add(f);
        chain.Reverse();
        return chain;
    }

    public override string ToString() => Path;
}

/// <summary>
/// The folders of an archive, built once from its items: implicit parents created, directory entries merged with them,
/// names kept as stored and compared case-sensitively (two entries that differ only in case both appear), entries
/// identified by <see cref="ArchiveItem.Index"/> (two entries with one path both appear). Names extraction would refuse
/// go to the pseudo-folder <see cref="Unsafe"/> at the root, each with its reason. A folder's listing reads only its own
/// children. Built without recursion, so a 1,000-deep chain needs no deep stack.
/// </summary>
public sealed class ArchiveTree
{
    /// <summary>The pseudo-folder's name.</summary>
    public const string UnsafeFolderName = "Names Osmium will not extract";

    private readonly Dictionary<int, string> _reasons = [];
    private readonly Dictionary<int, ArchiveFolder> _parentOf = [];

    private ArchiveTree(IReadOnlyList<ArchiveItem> items)
    {
        Items = items;
        Root = new ArchiveFolder("", "", null);
    }

    public ArchiveFolder Root { get; }
    /// <summary>The pseudo-folder of refused names; null when every name is safe.</summary>
    public ArchiveFolder? Unsafe { get; private set; }
    public IReadOnlyList<ArchiveItem> Items { get; }
    /// <summary>Every real folder (not the root, not the pseudo-folder).</summary>
    public int FolderTotal { get; private set; }
    /// <summary>Every file entry (directory entries excluded; refused names included).</summary>
    public int FileTotal { get; private set; }

    /// <summary>Tests: how many child entries folder listings read (to prove a listing never scans the archive).</summary>
    internal static long Visited;

    /// <summary>Why the item's name is refused, or null.</summary>
    public string? UnsafeReason(int index) => _reasons.GetValueOrDefault(index);

    /// <summary>The folder that lists the item (for search results and "show in folder").</summary>
    public ArchiveFolder FolderOf(int index) => _parentOf.TryGetValue(index, out var f) ? f : Root;

    /// <summary>The item's normalised path ("docs/a.txt"); its stored path for a refused name.</summary>
    public string DisplayPath(ArchiveItem item) => _reasons.ContainsKey(item.Index) ? item.Path : ArchivePath.Normalise(item.Path);

    /// <summary>Finds a folder by its normalised path; null when there is none.</summary>
    public ArchiveFolder? Find(string path)
    {
        var f = Root;
        if (path.Length == 0) return f;
        foreach (var part in path.Split('/'))
        {
            if (f.ByName is null || !f.ByName.TryGetValue(part, out var next)) return null;
            f = next;
        }
        return f;
    }

    /// <summary>Builds the tree.</summary>
    public static ArchiveTree Build(IReadOnlyList<ArchiveItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var t = new ArchiveTree(items);
        foreach (var item in items)
        {
            if (ArchivePath.IsUnsafe(item.Path) is { } why)
            {
                t.Unsafe ??= new ArchiveFolder(UnsafeFolderName, "", t.Root, isUnsafe: true);
                t._reasons[item.Index] = why;
                t._parentOf[item.Index] = t.Unsafe;
                if (!item.IsDirectory) { t.Unsafe.FileList.Add(item); t.FileTotal++; }
                else t.Unsafe.Entries.Add(item);
                continue;
            }
            string path = ArchivePath.Normalise(item.Path);
            if (path.Length == 0) continue; // "./" names the root itself
            if (item.IsDirectory)
            {
                t.FolderFor(path).Entries.Add(item);
                continue;
            }
            var parent = t.FolderFor(ArchivePath.FolderOf(path));
            parent.FileList.Add(item);
            t._parentOf[item.Index] = parent;
            t.FileTotal++;
        }
        t.Totals();
        return t;
    }

    /// <summary>The folder at <paramref name="path"/>, made (with its parents) when missing.</summary>
    private ArchiveFolder FolderFor(string path)
    {
        var f = Root;
        if (path.Length == 0) return f;
        int start = 0;
        while (start <= path.Length)
        {
            int slash = path.IndexOf('/', start);
            int end = slash < 0 ? path.Length : slash;
            string part = path[start..end];
            f.ByName ??= new Dictionary<string, ArchiveFolder>(StringComparer.Ordinal);
            if (!f.ByName.TryGetValue(part, out var next))
            {
                next = new ArchiveFolder(part, path[..end], f);
                f.ByName[part] = next;
                f.FolderList.Add(next);
                FolderTotal++;
            }
            f = next;
            if (slash < 0) break;
            start = slash + 1;
        }
        return f;
    }

    /// <summary>File counts, folder counts, sizes and times, from the deepest folders up (no recursion).</summary>
    private void Totals()
    {
        if (Unsafe is { } u) Root.FolderList.Insert(0, u);
        var order = new List<ArchiveFolder>();
        var pending = new Stack<ArchiveFolder>();
        pending.Push(Root);
        while (pending.TryPop(out var f))
        {
            order.Add(f);
            foreach (var c in f.FolderList) pending.Push(c);
        }
        for (int i = order.Count - 1; i >= 0; i--) Sum(order[i]);
    }

    private static void Sum(ArchiveFolder f)
    {
        long files = 0, folders = 0;
        long? size = 0;
        DateTime? modified = null;
        foreach (var e in f.Entries) modified = Later(modified, e.ModifiedUtc);
        foreach (var item in f.FileList)
        {
            files++;
            size = size is { } s && item.Size is { } n ? s + n : null;
            modified = Later(modified, item.ModifiedUtc);
        }
        foreach (var c in f.FolderList)
        {
            files += c.FileCount;
            folders += 1 + c.FolderCount;
            size = size is { } s && c.TotalSize is { } n ? s + n : null;
            modified = Later(modified, c.ModifiedUtc);
        }
        f.FileCount = files;
        f.FolderCount = folders;
        f.TotalSize = size;
        f.ModifiedUtc = modified;
    }

    private static DateTime? Later(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;

    /// <summary>The rows of one folder: its folders, then its files. Reads only that folder's children.</summary>
    public IReadOnlyList<ArchiveRow> List(ArchiveFolder folder)
    {
        var rows = new List<ArchiveRow>(folder.FolderList.Count + folder.FileList.Count);
        foreach (var f in folder.FolderList) rows.Add(ArchiveRow.ForFolder(f));
        foreach (var i in folder.FileList) rows.Add(ArchiveRow.ForFile(i, folder, _reasons.GetValueOrDefault(i.Index)));
        Interlocked.Add(ref Visited, rows.Count);
        return rows;
    }
}

/// <summary>One row of the archive browser: a folder or an entry, with what its columns show.</summary>
public sealed class ArchiveRow
{
    private ArchiveRow(string name, ArchiveFolder? folder, ArchiveItem? item, ArchiveFolder parent, string? unsafeReason)
    {
        Name = name;
        Folder = folder;
        Item = item;
        Parent = parent;
        UnsafeReason = unsafeReason;
    }

    public static ArchiveRow ForFolder(ArchiveFolder f) => new(f.Name, f, null, f.Parent!, null);

    public static ArchiveRow ForFile(ArchiveItem item, ArchiveFolder parent, string? unsafeReason) =>
        new(unsafeReason is null ? ArchivePath.NameOf(ArchivePath.Normalise(item.Path)) : item.Path, null, item, parent, unsafeReason);

    /// <summary>The name as stored (escape it before showing it).</summary>
    public string Name { get; }
    public ArchiveFolder? Folder { get; }
    public ArchiveItem? Item { get; }
    /// <summary>The folder this row is listed in.</summary>
    public ArchiveFolder Parent { get; }
    public string? UnsafeReason { get; }
    public bool IsFolder => Folder is not null;
    public long? Size => Folder is { } f ? f.TotalSize : Item!.Size;
    public long? PackedSize => Item?.PackedSize;
    public DateTime? ModifiedUtc => Folder is { } f ? f.ModifiedUtc : Item!.ModifiedUtc;
    public string? Method => Item?.Method;
    /// <summary>The extension used for the Type column and the icon (lower case with the dot; empty for none).</summary>
    public string Extension => IsFolder ? "" : ArchivePath.ExtensionOf(Name);
}
