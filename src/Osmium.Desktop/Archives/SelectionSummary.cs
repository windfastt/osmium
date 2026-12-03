using System.Globalization;

namespace Osmium.Desktop.Archives;

/// <summary>Sizes and counts as the archive browser writes them: "12.4 MB", "1,204 files".</summary>
public static class Amounts
{
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    /// <summary>"0 bytes", "1 byte", "512 bytes", "1.5 KB", "12.4 MB", "3.21 GB" (units of 1,024).</summary>
    public static string Size(long bytes) => bytes switch
    {
        1 => "1 byte",
        < 1024 => bytes.ToString("N0", C) + " bytes",
        < 1L << 20 => (bytes / 1024.0).ToString("0.#", C) + " KB",
        < 1L << 30 => (bytes / 1048576.0).ToString("0.#", C) + " MB",
        < 1L << 40 => (bytes / 1073741824.0).ToString("0.##", C) + " GB",
        _ => (bytes / 1099511627776.0).ToString("#,0.##", C) + " TB",
    };

    /// <summary>"1 file", "1,204 files".</summary>
    public static string Count(long n, string one, string many) => n.ToString("N0", C) + " " + (n == 1 ? one : many);

    public static string Files(long n) => Count(n, "file", "files");
    public static string Folders(long n) => Count(n, "folder", "folders");
}

/// <summary>What a selection holds: files (a folder counts by its contents), their total size when known.</summary>
public sealed record SelectionSummary(long Files, long? Bytes, int Folders, int Rows)
{
    /// <summary>Sums the selected rows.</summary>
    public static SelectionSummary Of(IEnumerable<ArchiveRow> rows)
    {
        long files = 0;
        long? bytes = 0;
        int folders = 0, count = 0;
        foreach (var r in rows)
        {
            count++;
            if (r.Folder is { } f)
            {
                folders++;
                files += f.FileCount;
                bytes = bytes is { } b && f.TotalSize is { } s ? b + s : null;
            }
            else
            {
                files++;
                bytes = bytes is { } b && r.Item!.Size is { } s ? b + s : null;
            }
        }
        return new SelectionSummary(files, bytes, folders, count);
    }

    /// <summary>"3 files, 12.4 MB selected"; "3 files (size unknown) selected"; empty when nothing is selected.</summary>
    public string Text => Rows == 0 ? ""
        : Amounts.Files(Files) + (Bytes is { } b ? ", " + Amounts.Size(b) : " (size unknown)") + " selected";
}
