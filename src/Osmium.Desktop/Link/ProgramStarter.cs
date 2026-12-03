using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Osmium.Desktop.Link;

/// <summary>
/// Starts the program folder's other executable and nothing else: the file is opened and checked by the whole-path rule
/// (<see cref="ProgramFiles.OpenChecked"/>), held open (read sharing only) until <c>CreateProcessW</c> has returned, and
/// started by that path as the application name (never a search through <c>PATH</c> or the current folder), with a
/// quoted command line, no inherited handles and the program folder as the working folder. No secret is ever passed.
/// </summary>
[SupportedOSPlatform("windows")]
public static unsafe partial class ProgramStarter
{
    /// <summary>A started process: its kept handle and its id.</summary>
    public sealed record Started(SafeProcessHandle Handle, int Id);

    /// <summary>Starts <paramref name="name"/> from the program folder with <paramref name="arguments"/> (each quoted when
    /// it holds a space); null when the check or the start failed (logged with the reason).</summary>
    public static Started? Start(string name, params string[] arguments)
    {
        using var held = ProgramFiles.OpenChecked(ProgramFiles.Folder, name, out var reason);
        if (held is null)
        {
            AppLog.Error($"{name} was not started: {reason}");
            return null;
        }
        var line = new System.Text.StringBuilder().Append('"').Append(held.Path).Append('"');
        foreach (var a in arguments)
            line.Append(' ').Append(a.Contains(' ', StringComparison.Ordinal) || a.Length == 0 ? "\"" + a.Replace("\"", "", StringComparison.Ordinal) + "\"" : a);
        char[] command = (line + "\0").ToCharArray(); // CreateProcessW may write to it
        var startup = new STARTUPINFOW { cb = (uint)sizeof(STARTUPINFOW) };
        PROCESS_INFORMATION info;
        bool ok;
        fixed (char* app = held.Path)
        fixed (char* cmd = command)
        fixed (char* folder = ProgramFiles.Folder)
            ok = CreateProcessW(app, cmd, 0, 0, false, CreateUnicodeEnvironment, 0, folder, &startup, &info);
        if (!ok)
        {
            AppLog.Error($"{name} could not be started (error {Marshal.GetLastPInvokeError()}).");
            return null;
        }
        CloseHandle(info.hThread);
        return new Started(new SafeProcessHandle(info.hProcess, ownsHandle: true), (int)info.dwProcessId);
    }

    /// <summary>
    /// Shows <paramref name="path"/> in Explorer: a file selected in its folder, or a folder opened. Explorer is started
    /// by its full path (<c>%SystemRoot%\explorer.exe</c>, never found through a search) with the Windows folder as its
    /// working folder. False when it could not be started (logged).
    /// </summary>
    public static bool ShowInExplorer(string path)
    {
        string full = Path.GetFullPath(path);
        if (ProgramFiles.ExplorerArguments(full, File.Exists(full)) is not { } arguments) return false;
        var started = StartWindowsProgram("explorer.exe", arguments);
        started?.Handle.Dispose();
        return started is not null;
    }

    /// <summary>A program of Windows' own folder, by full path, with that folder as its working folder.</summary>
    private static Started? StartWindowsProgram(string name, string arguments)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string app = Path.Combine(windows, name);
        char[] command = ("\"" + app + "\" " + arguments + "\0").ToCharArray();
        var startup = new STARTUPINFOW { cb = (uint)sizeof(STARTUPINFOW) };
        PROCESS_INFORMATION info;
        bool ok;
        fixed (char* a = app)
        fixed (char* cmd = command)
        fixed (char* folder = windows)
            ok = CreateProcessW(a, cmd, 0, 0, false, CreateUnicodeEnvironment, 0, folder, &startup, &info);
        if (!ok)
        {
            AppLog.Error($"{name} could not be started (error {Marshal.GetLastPInvokeError()}).");
            return null;
        }
        CloseHandle(info.hThread);
        return new Started(new SafeProcessHandle(info.hProcess, ownsHandle: true), (int)info.dwProcessId);
    }

    private const uint CreateUnicodeEnvironment = 0x400;

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOW
    {
        public uint cb;
        public char* lpReserved, lpDesktop, lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(char* application, char* commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, char* currentDirectory, STARTUPINFOW* startup,
        PROCESS_INFORMATION* info);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
