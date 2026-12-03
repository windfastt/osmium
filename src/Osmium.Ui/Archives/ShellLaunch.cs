using System.Runtime.InteropServices;

namespace Osmium.Ui.Archives;

/// <summary>
/// Starting what the user chose from the Archives page: a file opened from an archive (the "open" verb), a folder shown
/// in Explorer, a recovery report. Only through ShellExecuteExW, only with a path Osmium wrote. Tests replace the launch
/// (<see cref="Override"/>) and record the path instead.
/// </summary>
internal static partial class ShellLaunch
{
    /// <summary>Tests and the self-test: called instead of the shell with the path that would be opened.</summary>
    internal static Action<string>? Override { get; set; }

    /// <summary>Opens <paramref name="path"/> with its program; returns why it could not, or null.</summary>
    public static string? Open(string path)
    {
        if (Override is { } record)
        {
            record(path);
            return null;
        }
        if (!OperatingSystem.IsWindows()) return "Opening files from archives works on Windows only.";
        return Execute(path);
    }

    /// <summary>Whether Windows itself counts this extension as dangerous to open (AssocIsDangerous); false elsewhere.</summary>
    public static bool IsDangerous(string extension)
    {
        if (!OperatingSystem.IsWindows() || extension.Length == 0) return false;
        try { return AssocIsDangerous(extension) != 0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    private static unsafe string? Execute(string path)
    {
        nint verb = Marshal.StringToHGlobalUni("open"), file = Marshal.StringToHGlobalUni(path);
        try
        {
            var info = new ShellExecuteInfo
            {
                Size = (uint)sizeof(ShellExecuteInfo),
                Mask = 0x00000100, // SEE_MASK_NOASYNC; the shell's own "open with" question stays
                Verb = verb,
                File = file,
                Show = 1, // SW_SHOWNORMAL
            };
            if (ShellExecuteExW(ref info) != 0) return null;
            int error = Marshal.GetLastPInvokeError();
            return error == 1155 /* no association */ ? "Windows has no program for this kind of file." : $"Windows could not open the file (error {error}).";
        }
        finally
        {
            Marshal.FreeHGlobal(verb);
            Marshal.FreeHGlobal(file);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShellExecuteInfo
    {
        public uint Size;
        public uint Mask;
        public nint Window;
        public nint Verb;
        public nint File;
        public nint Parameters;
        public nint Directory;
        public int Show;
        public nint InstApp;
        public nint IdList;
        public nint Class;
        public nint ClassKey;
        public uint HotKey;
        public nint IconOrMonitor;
        public nint Process;
    }

    [LibraryImport("shell32.dll", SetLastError = true)]
    private static partial int ShellExecuteExW(ref ShellExecuteInfo info);

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int AssocIsDangerous(string association);
}

/// <summary>
/// File-type names for the Type column, from the shell by extension (SHGetFileInfo on a synthetic name made only of the
/// extension, never the archive's own name); elsewhere "TXT file". Cached per extension.
/// </summary>
internal static partial class ShellTypes
{
    private static readonly Dictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The type name for a lower-case extension with its dot (".txt"); "File" when there is none.</summary>
    public static string NameOf(string extension)
    {
        if (!IsPlain(extension)) return "File";
        lock (Cache)
        {
            if (Cache.TryGetValue(extension, out var known)) return known;
            string name = (OperatingSystem.IsWindows() ? FromShell(extension) : null) ?? extension[1..].ToUpperInvariant() + " file";
            Cache[extension] = name;
            return name;
        }
    }

    /// <summary>An extension of letters and digits only, at most 16 characters after the dot.</summary>
    internal static bool IsPlain(string extension) =>
        extension.Length is > 1 and <= 17 && extension[0] == '.' && extension.AsSpan(1).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789") < 0;

    private static unsafe string? FromShell(string extension)
    {
        const uint UseFileAttributes = 0x10, TypeName = 0x400, Normal = 0x80;
        var info = new FileInfoW();
        try
        {
            if (SHGetFileInfoW("x" + extension, Normal, ref info, (uint)sizeof(FileInfoW), TypeName | UseFileAttributes) == 0) return null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
        string name = new string(info.TypeName, 0, 80).TrimEnd('\0');
        return name.Length == 0 ? null : Core.Text.DisplayText.Escape(name);
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct FileInfoW
    {
        public nint Icon;
        public int IconIndex;
        public uint Attributes;
        public fixed char DisplayName[260];
        public fixed char TypeName[80];
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfoW(string path, uint attributes, ref FileInfoW info, uint size, uint flags);
}
