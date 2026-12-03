using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Osmium.Ui.Host;

/// <summary>
/// The window process takes the foreground for what it shows at the tray's request (the tray passes it the right
/// first). When Windows refuses, the taskbar button flashes, so a password prompt from Explorer never sits unnoticed
/// behind Explorer.
/// </summary>
internal static partial class Foreground
{
    /// <summary>Brings <paramref name="window"/> to the front, or flashes its taskbar button; true when it came to the front.</summary>
    public static bool Bring(Window window)
    {
        window.Activate();
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == 0) return true;
        if (SetForegroundWindow(hwnd)) return true;
        var info = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(), hwnd = hwnd, dwFlags = FlashAll | FlashTimerNoForeground, uCount = 3,
        };
        FlashWindowEx(ref info);
        Desktop.Link.AppLog.Info("Windows kept the foreground elsewhere; the window's taskbar button flashes.");
        return false;
    }

    private const uint FlashAll = 0x3, FlashTimerNoForeground = 0xC;

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public nint hwnd;
        public uint dwFlags, uCount, dwTimeout;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref FLASHWINFO info);
}
