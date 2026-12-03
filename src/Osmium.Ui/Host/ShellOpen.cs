using System.Runtime.InteropServices;

namespace Osmium.Ui.Host;

/// <summary>
/// The only way the window process starts anything besides <c>Osmium.App.exe</c>: <c>ShellExecuteExW</c> of a file, a
/// folder or an <c>https</c> link the user chose (a licence file in the program folder, the project's page), so Windows
/// opens it with the program the user set for it.
/// </summary>
internal static partial class ShellOpen
{
    /// <summary>Opens <paramref name="target"/>: a whole path that exists, or an <c>https</c> URL. False when refused or
    /// when Windows could not open it (logged).</summary>
    public static bool Open(string target)
    {
        bool url = Uri.TryCreate(target, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;
        bool file = !url && Path.IsPathFullyQualified(target) && (File.Exists(target) || Directory.Exists(target));
        if (!url && !file)
        {
            Desktop.Link.AppLog.Warn("Not opened (neither an existing file nor an https link): " + target);
            return false;
        }
        if (!OperatingSystem.IsWindows()) return false;
        var info = new SHELLEXECUTEINFOW { cbSize = (uint)Marshal.SizeOf<SHELLEXECUTEINFOW>(), fMask = NoUi, nShow = 1 /* SW_SHOWNORMAL */ };
        var verb = Marshal.StringToHGlobalUni("open");
        var file1 = Marshal.StringToHGlobalUni(target);
        try
        {
            info.lpVerb = verb;
            info.lpFile = file1;
            if (ShellExecuteExW(ref info)) return true;
            Desktop.Link.AppLog.Warn($"Windows could not open {target} (error {Marshal.GetLastPInvokeError()}).");
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(verb);
            Marshal.FreeHGlobal(file1);
        }
    }

    private const uint NoUi = 0x00000400; // SEE_MASK_FLAG_NO_UI

    [StructLayout(LayoutKind.Sequential)]
    private struct SHELLEXECUTEINFOW
    {
        public uint cbSize, fMask;
        public nint hwnd, lpVerb, lpFile, lpParameters, lpDirectory;
        public int nShow;
        public nint hInstApp, lpIDList, lpClass, hkeyClass;
        public uint dwHotKey;
        public nint hIconOrMonitor, hProcess;
    }

    [LibraryImport("shell32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShellExecuteExW(ref SHELLEXECUTEINFOW info);
}
