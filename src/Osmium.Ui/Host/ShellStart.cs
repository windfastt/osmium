using System.Runtime.InteropServices;

namespace Osmium.Ui.Host;

/// <summary>
/// The one place the window process asks Windows to start something. Explorer is started by its full path with the
/// Windows folder as its working folder (<see cref="Desktop.Link.ProgramStarter.ShowInExplorer"/>); files, folders and
/// links are opened through <c>ShellExecuteExW</c> with the Windows folder as the working folder too. Never the opened
/// file's own folder: a file opened from an archive sits beside the archive's other files, and a program started there
/// would look for its libraries among them.
/// </summary>
internal static partial class ShellStart
{
    /// <summary>Tests and the self-test: called instead of Explorer with the path that would be shown.</summary>
    internal static Action<string>? RevealOverride { get; set; }

    /// <summary>What is handed to <c>ShellExecuteExW</c>: the verb, the file, the working folder and the mask bits.</summary>
    internal readonly record struct Request(string Verb, string File, string Directory, uint Mask);

    /// <summary>The fixed working folder for everything started: the Windows folder.</summary>
    internal static string WorkingFolder => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    /// <summary>The request that opens <paramref name="target"/> with its program, started in <paramref name="workingFolder"/>.</summary>
    internal static Request For(string target, uint mask, string workingFolder) => new("open", target, workingFolder, mask);

    /// <summary>Shows <paramref name="path"/> in Explorer: a file selected in its folder, or a folder opened. False when
    /// it could not be (logged) or off Windows.</summary>
    public static bool ShowInExplorer(string path)
    {
        if (RevealOverride is { } record)
        {
            record(path);
            return true;
        }
        return OperatingSystem.IsWindows() && Desktop.Link.ProgramStarter.ShowInExplorer(path);
    }

    /// <summary>Runs <paramref name="request"/>; 0 when Windows started it, else the error Windows reported.</summary>
    internal static unsafe int Execute(Request request)
    {
        nint verb = Marshal.StringToHGlobalUni(request.Verb), file = Marshal.StringToHGlobalUni(request.File),
            directory = Marshal.StringToHGlobalUni(request.Directory);
        try
        {
            var info = new ShellExecuteInfo
            {
                Size = (uint)sizeof(ShellExecuteInfo),
                Mask = request.Mask,
                Verb = verb,
                File = file,
                Directory = directory,
                Show = 1, // SW_SHOWNORMAL
            };
            return ShellExecuteExW(ref info) != 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        finally
        {
            Marshal.FreeHGlobal(verb);
            Marshal.FreeHGlobal(file);
            Marshal.FreeHGlobal(directory);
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
}
