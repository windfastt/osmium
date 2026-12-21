using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Osmium.Ui.Host;

/// <summary>
/// The window process takes the foreground for what it shows at the tray's request (the tray passes it the right
/// first). When Windows refuses, the taskbar button flashes, so a password prompt from Explorer never sits unnoticed
/// behind Explorer, and screen readers announce what is waiting.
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
        int hr = Announce(hwnd, Announcement(window.Title));
        Desktop.Link.AppLog.Info($"Windows kept the foreground elsewhere; the window's taskbar button flashes (announced: 0x{hr:X8}).");
        return false;
    }

    /// <summary>What a screen reader says when the window could not come to the front.</summary>
    internal static string Announcement(string? title) =>
        string.IsNullOrWhiteSpace(title) || title == "Osmium"
            ? "Osmium is waiting for you. Its taskbar button is flashing."
            : $"Osmium is waiting for you: {title}. Its taskbar button is flashing.";

    /// <summary>Raises a UI Automation notification from the window, which screen readers speak even when another
    /// program has the foreground. Returns the HRESULT.</summary>
    private static int Announce(nint hwnd, string text)
    {
        try
        {
            int hr = UiaHostProviderFromHwnd(hwnd, out nint provider);
            if (hr < 0 || provider == 0) return hr;
            try { return UiaRaiseNotificationEvent(provider, NotificationKindOther, NotificationProcessingImportantMostRecent, text, "Osmium.Foreground"); }
            finally { Marshal.Release(provider); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return e.HResult; }
    }

    private const int NotificationKindOther = 4, NotificationProcessingImportantMostRecent = 1;

    [LibraryImport("uiautomationcore.dll")]
    private static partial int UiaHostProviderFromHwnd(nint hwnd, out nint provider);

    [LibraryImport("uiautomationcore.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int UiaRaiseNotificationEvent(nint provider, int kind, int processing,
        [MarshalAs(UnmanagedType.BStr)] string displayString, [MarshalAs(UnmanagedType.BStr)] string activityId);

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
