using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Osmium.Desktop.Archives;

/// <summary>
/// Whether a path lies inside a folder, by whole final paths: a path is inside only when its full final path equals the
/// folder's or starts with it followed by a directory separator (so "…\tmp" never contains "…\tmp-x"), compared
/// case-insensitively on Windows and ordinally elsewhere. For the parts of a path that exist, the final path comes from
/// the file system (on Windows GetFinalPathNameByHandle, which resolves 8.3 short names, junctions and symbolic links;
/// elsewhere each link along the path is resolved), so a path that leads out through a link counts as outside.
/// </summary>
public static partial class PathContainment
{
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or lies below it.</summary>
    public static bool IsInside(string root, string path)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(path);
        string r, p;
        try
        {
            r = Trim(FinalPath(root));
            p = Trim(FinalPath(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
        if (p.Equals(r, Comparison)) return true;
        return p.Length > r.Length && p.StartsWith(r, Comparison) && IsSeparator(p[r.Length])
            || r.Length > 0 && IsSeparator(r[^1]) && p.StartsWith(r, Comparison);
    }

    /// <summary>Strictly below <paramref name="root"/> (not the root itself).</summary>
    public static bool IsBelow(string root, string path) => IsInside(root, path) && !SamePath(root, path);

    /// <summary>Whether the full path <paramref name="path"/> lies strictly below the full path <paramref name="root"/>
    /// by name alone, without touching the disk (links are not followed): the root followed by a separator starts the
    /// path, and a drive's root keeps its own separator, so "C:\" contains "C:\x" and "D:\x" never contains "D:\x-y".</summary>
    public static bool IsBelowByName(string root, string path, StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        string r = Trim(root);
        string prefix = r.Length > 0 && IsSeparator(r[^1]) ? r : r + Path.DirectorySeparatorChar;
        return path.Length > prefix.Length && path.StartsWith(prefix, comparison);
    }

    /// <summary>Whether two paths name the same final path.</summary>
    public static bool SamePath(string a, string b)
    {
        try { return Trim(FinalPath(a)).Equals(Trim(FinalPath(b)), Comparison); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    private static bool IsSeparator(char c) => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;

    /// <summary>Removes trailing separators, except from a root ("C:\", "/").</summary>
    private static string Trim(string p)
    {
        string root = Path.GetPathRoot(p) ?? "";
        while (p.Length > root.Length && IsSeparator(p[^1])) p = p[..^1];
        return p;
    }

    /// <summary>
    /// The full final path: <see cref="Path.GetFullPath(string)"/>, then the deepest part that exists resolved through
    /// the file system, with the parts that do not exist yet appended.
    /// </summary>
    public static string FinalPath(string path)
    {
        string full = Path.GetFullPath(path);
        string existing = full;
        var rest = new Stack<string>();
        while (!File.Exists(existing) && !Directory.Exists(existing) && !IsLink(existing))
        {
            string? parent = Path.GetDirectoryName(Trim(existing));
            if (parent is null) return full;
            rest.Push(Path.GetFileName(Trim(existing)));
            existing = parent;
        }
        string final = OperatingSystem.IsWindows() ? WindowsFinal(existing) ?? existing : UnixFinal(existing);
        while (rest.TryPop(out var part)) final = Path.Combine(final, part);
        return final;
    }

    private static bool IsLink(string path)
    {
        try { return new FileInfo(path).LinkTarget is not null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Each component resolved through any link it is (a link to a link too), from the root down.</summary>
    private static string UnixFinal(string full)
    {
        string root = Path.GetPathRoot(full) ?? "/";
        var parts = new Queue<string>(full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries));
        string current = root;
        int hops = 0;
        while (parts.TryDequeue(out var part))
        {
            if (part == ".") continue;
            if (part == "..") { current = Path.GetDirectoryName(current) ?? root; continue; }
            string next = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (info.LinkTarget is { } target)
            {
                if (++hops > 40) throw new IOException("Too many links in the path.");
                string resolved = Path.IsPathRooted(target) ? target : Path.Combine(current, target);
                string rroot = Path.GetPathRoot(resolved) ?? root;
                var remaining = new List<string>(resolved[rroot.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries));
                remaining.AddRange(parts);
                parts = new Queue<string>(remaining);
                current = rroot;
                continue;
            }
            current = next;
        }
        return current;
    }

    private static string? WindowsFinal(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Opening a folder needs backup semantics; links are followed, so the final path is the target's.
        using SafeFileHandle h = CreateFileW(path, 0, 7 /* share read, write, delete */, 0, 3 /* open existing */, 0x02000000, 0);
        if (h.IsInvalid) throw new IOException($"Cannot open the path ({Marshal.GetLastPInvokeError()}).");
        var buffer = new char[1024];
        while (true)
        {
            uint n;
            unsafe
            {
                fixed (char* b = buffer) n = GetFinalPathNameByHandleW(h, b, (uint)buffer.Length, 0);
            }
            if (n == 0) throw new IOException($"Cannot read the final path ({Marshal.GetLastPInvokeError()}).");
            if (n < buffer.Length)
            {
                string s = new(buffer, 0, (int)n);
                if (s.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + s[8..];
                if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) return s[4..];
                return s;
            }
            if (n > 32_768) throw new IOException("The final path is too long.");
            buffer = new char[n + 1];
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint length, uint flags);
}
