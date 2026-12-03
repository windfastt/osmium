using System.Text;
using System.Text.RegularExpressions;

namespace Osmium.Desktop.Archives;

/// <summary>What a search found: the rows shown (at most <see cref="ItemFilter.MaxShown"/>) and how many more matched.</summary>
public sealed record FilterResult(string Query, IReadOnlyList<ArchiveRow> Rows, int More)
{
    public int Total => Rows.Count + More;
}

/// <summary>
/// Search across every name in an archive: a case-insensitive substring, or a glob when the text holds '*' or '?'
/// (matched against the whole name, "*.txt"). Folders and files both match by their own name; results are flat, each
/// with its folder. At most <see cref="MaxShown"/> are kept; the rest are counted.
/// </summary>
public static class ItemFilter
{
    public const int MaxShown = 10_000;

    /// <summary>Whether <paramref name="query"/> is a glob.</summary>
    public static bool IsGlob(string query) => query.AsSpan().IndexOfAny('*', '?') >= 0;

    /// <summary>A test of names for <paramref name="query"/> (trimmed); null for an empty query.</summary>
    public static Func<string, bool>? Matcher(string query)
    {
        query = query.Trim();
        if (query.Length == 0) return null;
        if (!IsGlob(query)) return name => name.Contains(query, StringComparison.CurrentCultureIgnoreCase);
        var sb = new StringBuilder("^");
        foreach (char c in query)
            sb.Append(c switch { '*' => ".*", '?' => ".", _ => Regex.Escape(c.ToString()) });
        sb.Append('$');
        var regex = new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline,
            TimeSpan.FromSeconds(1));
        return name => regex.IsMatch(name);
    }

    /// <summary>Searches the whole tree; checks <paramref name="ct"/> as it goes.</summary>
    public static FilterResult Run(ArchiveTree tree, string query, CancellationToken ct, int maxShown = MaxShown)
    {
        ArgumentNullException.ThrowIfNull(tree);
        var match = Matcher(query);
        if (match is null) return new FilterResult(query, [], 0);
        var rows = new List<ArchiveRow>();
        int more = 0, seen = 0;
        var pending = new Stack<ArchiveFolder>();
        pending.Push(tree.Root);
        while (pending.TryPop(out var folder))
        {
            foreach (var f in folder.Folders)
            {
                if ((++seen & 1023) == 0) ct.ThrowIfCancellationRequested();
                if (!f.IsUnsafe && match(f.Name)) Add(ArchiveRow.ForFolder(f));
            }
            foreach (var item in folder.Files)
            {
                if ((++seen & 1023) == 0) ct.ThrowIfCancellationRequested();
                var row = ArchiveRow.ForFile(item, folder, tree.UnsafeReason(item.Index));
                if (match(row.Name)) Add(row);
            }
            for (int i = folder.Folders.Count - 1; i >= 0; i--) pending.Push(folder.Folders[i]);
        }
        ct.ThrowIfCancellationRequested();
        return new FilterResult(query, rows, more);

        void Add(ArchiveRow row)
        {
            if (rows.Count < maxShown) rows.Add(row); else more++;
        }
    }
}
