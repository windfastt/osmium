using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Osmium.Desktop.Link;

/// <summary>
/// The whole-path rule for Osmium's own programs: the only programs either process starts are the other executable in
/// the program folder, by its full path, and each process accepts as its peer only that executable. A path counts only
/// when its final path (links and junctions resolved) is exactly the program folder followed by a separator and the
/// file's name, compared case-insensitively as a whole: never a prefix test, so <c>C:\Osmium-evil\…</c> does not pass
/// for <c>C:\Osmium</c>.
/// </summary>
public static partial class ProgramFiles
{
    /// <summary>The tray process's and the window process's executables.</summary>
    public const string Tray = "Osmium.App.exe", Window = "Osmium.Window.exe";

    /// <summary>The program folder: the folder this process's own files are in.</summary>
    public static string Folder => AppContext.BaseDirectory;

    /// <summary>The executable <paramref name="name"/> in <paramref name="folder"/> as a whole path.</summary>
    public static string PathOf(string folder, string name) => Path.Combine(Path.GetFullPath(folder), name);

    /// <summary>Whether <paramref name="candidate"/> is exactly <paramref name="name"/> in <paramref name="folder"/>:
    /// both made whole and compared as whole paths, ignoring case (Windows' file names) and the <c>\\?\</c> prefix.</summary>
    public static bool IsWholePath(string candidate, string folder, string name)
    {
        string expected = Path.GetFullPath(PathOf(folder, name));
        string actual = Path.GetFullPath(StripPrefix(candidate));
        return string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Explorer's arguments to show a whole path: <c>/select,"file"</c> for a file, the quoted folder otherwise;
    /// null for a path that is not whole or holds a quote or a control character (Windows paths never do).</summary>
    public static string? ExplorerArguments(string fullPath, bool isFile)
    {
        if (!Path.IsPathFullyQualified(fullPath) || fullPath.Any(c => c == '"' || char.IsControl(c))) return null;
        return isFile ? $"/select,\"{fullPath}\"" : $"\"{fullPath}\"";
    }

    /// <summary>A final path as Windows reports it, without its <c>\\?\</c> or <c>\\?\UNC\</c> prefix.</summary>
    public static string StripPrefix(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
        : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..]
        : path;

    /// <summary>
    /// Opens <paramref name="name"/> in <paramref name="folder"/> for reading, shared for reading only (no write or delete
    /// sharing), and checks that the opened file is that executable as a whole path and not reached through a link or
    /// junction. The caller keeps the returned file open until the program has started, so it cannot be replaced in
    /// between. Null with <paramref name="reason"/> when the check fails.
    /// </summary>
    public static HeldFile? OpenChecked(string folder, string name, out string? reason)
    {
        string path = PathOf(folder, name);
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            reason = $"{name} could not be opened: {e.Message}";
            return null;
        }
        string? final = FinalPath(stream.SafeFileHandle, path);
        if (final is null || !IsWholePath(final, folder, name))
        {
            stream.Dispose();
            reason = $"{name} is not the program folder's own file (it resolves to {final ?? "an unknown path"}).";
            return null;
        }
        reason = null;
        return new HeldFile(Path.GetFullPath(StripPrefix(final)), stream);
    }

    /// <summary>The final path of an open file: Windows' own answer, elsewhere the path itself when neither the file
    /// nor any folder above it is a link (null otherwise).</summary>
    private static string? FinalPath(SafeFileHandle handle, string path)
    {
        if (OperatingSystem.IsWindows()) return WindowsFinalPath(handle);
        FileSystemInfo? info = new FileInfo(path);
        while (info is not null)
        {
            if (info.LinkTarget is not null) return null;
            info = info switch { FileInfo f => f.Directory, DirectoryInfo d => d.Parent, _ => null };
        }
        return path;
    }

    /// <summary>The final path of the file at <paramref name="path"/> (opened with every sharing, read nothing), or null.</summary>
    public static string? FinalPathOf(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return FinalPath(f.SafeFileHandle, path) is { } final ? Path.GetFullPath(StripPrefix(final)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe string? WindowsFinalPath(SafeFileHandle handle)
    {
        uint size = 512;
        while (true)
        {
            char[] buffer = new char[size];
            uint n;
            fixed (char* p = buffer) n = GetFinalPathNameByHandleW(handle, p, size, 0);
            if (n == 0) return null;
            if (n < size) return new string(buffer, 0, (int)n);
            if (n > 32_768) return null;
            size = n + 1;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint size, uint flags);
}

/// <summary>A checked program file held open (read sharing only) until its program has started.</summary>
public sealed class HeldFile(string path, FileStream stream) : IDisposable
{
    /// <summary>The checked whole path, to start the program by.</summary>
    public string Path { get; } = path;

    public void Dispose() => stream.Dispose();
}
