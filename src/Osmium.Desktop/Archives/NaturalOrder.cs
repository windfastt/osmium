using System.Globalization;

namespace Osmium.Desktop.Archives;

/// <summary>
/// Names in the order people expect: "file2" before "file10", in the current culture, ignoring case, with an ordinal
/// tie-break so that two names never compare equal unless they are equal. Uses the culture's numeric ordering where the
/// runtime offers it (ICU), otherwise compares runs of digits by value itself.
/// </summary>
public sealed class NaturalOrder : IComparer<string>
{
    public static NaturalOrder Instance { get; } = new();

    private static readonly bool Numeric = ProbeNumeric();

    private static bool ProbeNumeric()
    {
        try
        {
            return CultureInfo.InvariantCulture.CompareInfo.Compare("a2", "a10", CompareOptions.NumericOrdering | CompareOptions.IgnoreCase) < 0;
        }
        catch (Exception e) when (e is ArgumentException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        int c = Numeric
            ? CultureInfo.CurrentCulture.CompareInfo.Compare(x, y, CompareOptions.NumericOrdering | CompareOptions.IgnoreCase)
            : ByDigitRuns(x, y);
        return c != 0 ? c : string.CompareOrdinal(x, y);
    }

    /// <summary>The fallback: text pieces by the culture ignoring case, digit runs by their value (then by length, so
    /// "01" follows "1").</summary>
    internal static int ByDigitRuns(string x, string y)
    {
        var ci = CultureInfo.CurrentCulture.CompareInfo;
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            bool dx = char.IsAsciiDigit(x[i]), dy = char.IsAsciiDigit(y[j]);
            int si = i, sj = j;
            if (dx && dy)
            {
                while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                while (j < y.Length && char.IsAsciiDigit(y[j])) j++;
                var a = x.AsSpan(si, i - si).TrimStart('0');
                var b = y.AsSpan(sj, j - sj).TrimStart('0');
                if (a.Length != b.Length) return a.Length.CompareTo(b.Length);
                int d = a.SequenceCompareTo(b);
                if (d != 0) return d;
                if (i - si != j - sj) return (i - si).CompareTo(j - sj);
                continue;
            }
            while (i < x.Length && char.IsAsciiDigit(x[i]) == dx) i++;
            while (j < y.Length && char.IsAsciiDigit(y[j]) == dy) j++;
            int t = ci.Compare(x, si, i - si, y, sj, j - sj, CompareOptions.IgnoreCase);
            if (t != 0) return t;
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}

/// <summary>The archive browser's sort orders: folders first in every order and either direction, stable.</summary>
public enum RowSort { Name, Size, Packed, Modified, Type, Method }

public static class RowOrder
{
    /// <summary>Compares two rows by <paramref name="sort"/> ascending, folders before files; names break ties.</summary>
    public static int Compare(ArchiveRow a, ArchiveRow b, RowSort sort, Func<ArchiveRow, string>? typeOf = null)
    {
        int f = FoldersFirst(a, b);
        if (f != 0) return f;
        int c = sort switch
        {
            RowSort.Size => Nullable.Compare(a.Size, b.Size),
            RowSort.Packed => Nullable.Compare(a.PackedSize, b.PackedSize),
            RowSort.Modified => Nullable.Compare(a.ModifiedUtc, b.ModifiedUtc),
            RowSort.Type => NaturalOrder.Instance.Compare(typeOf?.Invoke(a) ?? a.Extension, typeOf?.Invoke(b) ?? b.Extension),
            RowSort.Method => NaturalOrder.Instance.Compare(a.Method ?? "", b.Method ?? ""),
            _ => 0,
        };
        return c != 0 ? c : NaturalOrder.Instance.Compare(a.Name, b.Name);
    }

    /// <summary>-1 when only <paramref name="a"/> is a folder, 1 when only <paramref name="b"/> is.</summary>
    public static int FoldersFirst(ArchiveRow a, ArchiveRow b) => a.IsFolder == b.IsFolder ? 0 : a.IsFolder ? -1 : 1;

    /// <summary>Sorts rows stably (equal rows keep their order).</summary>
    public static List<ArchiveRow> Sort(IEnumerable<ArchiveRow> rows, RowSort sort, bool descending)
    {
        var keyed = rows.Select((r, i) => (Row: r, Index: i)).ToArray();
        Array.Sort(keyed, (x, y) =>
        {
            int f = FoldersFirst(x.Row, y.Row);
            if (f != 0) return f;
            int c = Compare(x.Row, y.Row, sort);
            if (descending) c = -c;
            return c != 0 ? c : x.Index.CompareTo(y.Index);
        });
        return keyed.Select(k => k.Row).ToList();
    }
}
