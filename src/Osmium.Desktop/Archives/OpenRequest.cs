using Osmium.Core.Archives;

namespace Osmium.Desktop.Archives;

/// <summary>
/// Opening one file of an archive: the extract request for exactly that entry (by its index, never by its name), into
/// an empty operation folder, and afterwards the one path to open, which is only ever the path the extractor reports
/// for that index.
/// </summary>
public sealed class OpenRequest
{
    private OpenRequest(ArchiveItem item, string operationFolder, ArchiveExtractRequest request)
    {
        Item = item;
        OperationFolder = operationFolder;
        Request = request;
    }

    public ArchiveItem Item { get; }
    public string OperationFolder { get; }
    public ArchiveExtractRequest Request { get; }

    /// <summary>
    /// The request for entry <paramref name="index"/>; null with <paramref name="refused"/> set when the entry cannot be
    /// opened (a folder, a link, a special entry or a name extraction refuses).
    /// </summary>
    public static OpenRequest? For(ArchiveTree tree, int index, string operationFolder, out string? refused)
    {
        ArgumentNullException.ThrowIfNull(tree);
        refused = null;
        if (index < 0 || index >= tree.Items.Count) { refused = "This entry is not in the archive."; return null; }
        var item = tree.Items[index];
        if (item.IsDirectory) refused = "This is a folder.";
        else if (item.IsLink) refused = "This entry is a link. Osmium does not extract links.";
        else if (item.IsSpecial) refused = "This entry is not a regular file. Osmium does not extract it.";
        else if (tree.UnsafeReason(index) is { } why) refused = $"Osmium does not extract this entry: its name is {why}.";
        if (refused is not null) return null;
        return new OpenRequest(item, operationFolder, new ArchiveExtractRequest
        {
            Indices = new HashSet<int> { index },
            StripPrefix = StoredFolderOf(item.Path),
            Overwrite = Core.Container.OverwriteMode.Rename,
        });
    }

    /// <summary>The stored folder of a stored path ("docs/img/a.png" → "docs/img"); null at the root.</summary>
    internal static string? StoredFolderOf(string stored)
    {
        int slash = stored.LastIndexOf('/');
        return slash <= 0 ? null : stored[..slash];
    }

    /// <summary>
    /// The path to open after extraction: the written path whose index is this entry's, when it is a regular file inside
    /// the operation folder; otherwise null with the reason taken from the result.
    /// </summary>
    public string? PathToOpen(ArchiveExtractResult result, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(result);
        reason = null;
        foreach (var w in result.Written)
        {
            if (w.Index != Item.Index) continue;
            if (!TempSession.IsRegularFileInside(OperationFolder, w.Path))
            {
                reason = "The extracted file is not where Osmium put it. Nothing was opened.";
                return null;
            }
            return w.Path;
        }
        reason = result.Errors.Count > 0 ? result.Errors[0]
            : result.SkippedUnsafe > 0 ? "Osmium does not extract this entry: its name is not safe."
            : result.SkippedLinks > 0 ? "This entry is a link. Osmium does not extract links."
            : result.SkippedUnsupported > 0 ? "Osmium cannot read this entry."
            : result.NeedNewerVersion > 0 ? "This file needs a newer version of Osmium."
            : "The file was not extracted.";
        return null;
    }
}

/// <summary>A selection prepared for dragging or copying: the extract request (by index) and the paths to hand out.</summary>
public sealed class HandOutRequest
{
    private HandOutRequest(IReadOnlySet<int> indices, string operationFolder, ArchiveExtractRequest request)
    {
        Indices = indices;
        OperationFolder = operationFolder;
        Request = request;
    }

    public IReadOnlySet<int> Indices { get; }
    public string OperationFolder { get; }
    public ArchiveExtractRequest Request { get; }

    /// <summary>
    /// The request for the selected rows: each file by its index, each folder by the indices of every file below it,
    /// with the current folder stripped when every selected entry is stored below it. Links, special entries and refused
    /// names are left out (the extractor would refuse them anyway).
    /// </summary>
    public static HandOutRequest For(ArchiveTree tree, IEnumerable<ArchiveRow> rows, ArchiveFolder current, string operationFolder)
    {
        var indices = new HashSet<int>();
        var pending = new Stack<ArchiveFolder>();
        foreach (var r in rows)
        {
            if (r.Folder is { } f) pending.Push(f);
            else if (r.Item is { } i) Add(i);
        }
        while (pending.TryPop(out var f))
        {
            foreach (var i in f.Files) Add(i);
            foreach (var c in f.Folders) pending.Push(c);
        }
        string? strip = current.Path.Length == 0 || current.IsUnsafe ? null : current.Path;
        if (strip is not null && indices.Any(i => !tree.Items[i].Path.StartsWith(strip + "/", StringComparison.Ordinal))) strip = null;
        return new HandOutRequest(indices, operationFolder, new ArchiveExtractRequest
        {
            Indices = indices,
            StripPrefix = strip,
            Overwrite = Core.Container.OverwriteMode.Rename,
        });

        void Add(ArchiveItem i)
        {
            if (!i.IsDirectory && !i.IsLink && !i.IsSpecial && tree.UnsafeReason(i.Index) is null) indices.Add(i.Index);
        }
    }

    /// <summary>The top-level files and folders the extraction made inside the operation folder, for the drag or the
    /// clipboard: each written path's first component below the folder. Paths outside it are never returned.</summary>
    public IReadOnlyList<string> TopLevel(ArchiveExtractResult result)
    {
        var top = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var w in result.Written)
        {
            if (!Indices.Contains(w.Index) || !TempSession.IsRegularFileInside(OperationFolder, w.Path)) continue;
            string rel = Path.GetRelativePath(OperationFolder, w.Path);
            int sep = rel.IndexOf(Path.DirectorySeparatorChar);
            string first = Path.Combine(OperationFolder, sep < 0 ? rel : rel[..sep]);
            if (seen.Add(first) && PathContainment.IsBelow(OperationFolder, first)) top.Add(first);
        }
        return top;
    }
}

/// <summary>Which selections may be dragged out or copied (decision D14): at most 1,000 files and 256 MiB by declared
/// size; an unknown size counts as too large.</summary>
public static class DragLimits
{
    public const int MaxFiles = 1_000;
    public const long MaxBytes = 256L << 20;

    /// <summary>The refusal shown for larger selections.</summary>
    public const string TooLarge = "Large selections: use Extract selected.";

    /// <summary>Null when <paramref name="summary"/> may be dragged or copied, otherwise the reason.</summary>
    public static string? Check(SelectionSummary summary, int maxFiles = MaxFiles, long maxBytes = MaxBytes)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (summary.Files == 0) return "The selection holds no files.";
        if (summary.Files > maxFiles || summary.Bytes is not { } b || b > maxBytes) return TooLarge;
        return null;
    }
}
