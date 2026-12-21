using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Osmium.Desktop.Link;
using Osmium.Desktop.Tray;
using Osmium.Tray.Platform;

namespace Osmium.Tray.Host.Tray;

/// <summary>
/// The notification-area icon through <c>Shell_NotifyIconW</c> (<c>NOTIFYICON_VERSION_4</c>), owned by the tray window:
/// the application icon at the small-icon size for the taskbar's DPI, the job-progress frames drawn by
/// <see cref="RingRasteriser"/> (every <c>HICON</c> and bitmap destroyed when replaced), the tooltip and balloons. Each
/// call's result is logged when it fails.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class NotifyIcon(TrayWindow window) : ITrayIcon, IDisposable
{
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    private const uint NIIF_INFO = 1, NIIF_WARNING = 2, NIIF_ERROR = 3, NIIF_RESPECT_QUIET_TIME = 0x80;
    private const uint NOTIFYICON_VERSION_4 = 4;
    private const int SM_CXSMICON = 49;

    private readonly Dictionary<(int Size, int Bucket, bool Paused, bool Failed, bool Light), nint> _frames = [];
    private nint _appIcon;
    private int _appIconSize;
    private string _tip = "Osmium";
    private TrayProgress? _progress;

    public bool Add()
    {
        var d = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        if (!Shell_NotifyIconW(NIM_ADD, &d))
        {
            // Explorer may still be starting; the host tries again. The log says why Windows refused.
            int error = Marshal.GetLastPInvokeError();
            bool taskbar;
            fixed (char* name = "Shell_TrayWnd") taskbar = FindWindowW(name, null) != 0;
            AppLog.Warn($"The notification-area icon was not added (Shell_NotifyIcon NIM_ADD failed, error {error}; "
                + $"taskbar window {(taskbar ? "present" : "absent")}).");
            return false;
        }
        d.uVersion = NOTIFYICON_VERSION_4;
        if (!Shell_NotifyIconW(NIM_SETVERSION, &d)) AppLog.Warn("The notification-area icon's version was not set.");
        return true;
    }

    public void Remove()
    {
        var d = Data(0);
        if (!Shell_NotifyIconW(NIM_DELETE, &d)) AppLog.Info($"The notification-area icon was already gone (NIM_DELETE, error {Marshal.GetLastPInvokeError()}).");
    }

    public void SetTooltip(string text)
    {
        _tip = TrayText.Truncate(text, TrayText.TooltipMax);
        Modify(NIF_TIP | NIF_SHOWTIP);
    }

    public void SetProgress(TrayProgress? progress)
    {
        _progress = progress;
        Modify(NIF_ICON);
    }

    public bool ShowBalloon(NotifyKind kind, string title, string body)
    {
        var d = Data(NIF_INFO);
        Copy(TrayText.Truncate(body, TrayText.BalloonBodyMax), d.szInfo, 256);
        Copy(TrayText.Truncate(title, TrayText.BalloonTitleMax), d.szInfoTitle, 64);
        d.dwInfoFlags = (kind switch { NotifyKind.Error => NIIF_ERROR, NotifyKind.Warning => NIIF_WARNING, _ => NIIF_INFO }) | NIIF_RESPECT_QUIET_TIME;
        bool ok = Shell_NotifyIconW(NIM_MODIFY, &d);
        if (!ok) AppLog.Warn("A notification could not be shown (Shell_NotifyIcon NIF_INFO failed).");
        return ok;
    }

    /// <summary>The theme or the DPI changed: the frames are drawn again.</summary>
    public void Redraw()
    {
        DestroyFrames();
        Modify(NIF_ICON);
    }

    private void Modify(uint flags)
    {
        var d = Data(flags);
        if (Shell_NotifyIconW(NIM_MODIFY, &d)) { _lastModifyError = 0; return; }
        // Logged once per distinct error: the tooltip and frames change often.
        int error = Marshal.GetLastPInvokeError();
        if (error == _lastModifyError) return;
        _lastModifyError = error;
        AppLog.Warn($"The notification-area icon was not updated (Shell_NotifyIcon NIM_MODIFY failed, error {error}).");
    }

    private int _lastModifyError;
    private int _framesSize;

    private NOTIFYICONDATAW Data(uint flags)
    {
        var d = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = window.Handle,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = TrayMessages.IconCallback,
        };
        if ((flags & NIF_ICON) != 0) d.hIcon = CurrentIcon();
        if ((flags & NIF_TIP) != 0) Copy(_tip, d.szTip, 128);
        return d;
    }

    private static void Copy(string text, char* to, int capacity)
    {
        int n = Math.Min(text.Length, capacity - 1);
        for (int i = 0; i < n; i++) to[i] = text[i];
        to[n] = '\0';
    }

    private int IconSize()
    {
        uint dpi = GetDpiForWindow(window.Handle);
        int size = GetSystemMetricsForDpi(SM_CXSMICON, dpi == 0 ? 96 : dpi);
        return size <= 0 ? 16 : size;
    }

    private nint CurrentIcon()
    {
        int size = IconSize();
        if (size != _framesSize) { DestroyFrames(); _framesSize = size; } // the taskbar's DPI changed: frames at the new size
        if (_progress is not { } p) return AppIcon(size);
        bool light = Registration.TaskbarIsLight();
        var key = (size, p.Bucket, p.Paused, p.Failed, light);
        if (_frames.TryGetValue(key, out nint icon)) return icon;
        icon = ToIcon(size, RingRasteriser.Draw(size, p.Bucket, p.Paused, p.Failed, light));
        if (icon == 0) return AppIcon(size);
        _frames[key] = icon;
        return icon;
    }

    private nint AppIcon(int size)
    {
        if (_appIcon != 0 && _appIconSize == size) return _appIcon;
        if (_appIcon != 0) DestroyIcon(_appIcon);
        _appIcon = 0;
        // The executable's own icon (its icon group, which the build names 32512), the image closest to the size.
        nint icon = LoadImageW(GetModuleHandleW(null), 32512, ImageIcon, size, size, 0);
        if (icon == 0)
        {
            AppLog.Warn("The application icon could not be loaded; Windows' default icon is shown.");
            icon = LoadImageW(0, 32512, ImageIcon, size, size, LrShared);
            return icon; // shared: never destroyed
        }
        _appIcon = icon;
        _appIconSize = size;
        return icon;
    }

    /// <summary>A premultiplied 32-bpp frame as an icon: a top-down DIB section and an empty mask, through
    /// <c>CreateIconIndirect</c>; both bitmaps are deleted once the icon holds its own copies.</summary>
    private static nint ToIcon(int size, uint[] pixels)
    {
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = size, biHeight = -size, biPlanes = 1, biBitCount = 32,
        };
        nint color = CreateDIBSection(0, &header, 0, out void* bits, 0, 0);
        if (color == 0) return 0;
        nint mask = 0;
        try
        {
            fixed (uint* from = pixels) Buffer.MemoryCopy(from, bits, (long)size * size * 4, (long)size * size * 4);
            var zeros = new byte[(size + 15) / 16 * 2 * size];
            fixed (byte* z = zeros) mask = CreateBitmap(size, size, 1, 1, z);
            var info = new ICONINFO { fIcon = 1, hbmMask = mask, hbmColor = color };
            return CreateIconIndirect(&info);
        }
        finally
        {
            DeleteObject(color);
            if (mask != 0) DeleteObject(mask);
        }
    }

    private void DestroyFrames()
    {
        foreach (var icon in _frames.Values) DestroyIcon(icon);
        _frames.Clear();
    }

    public void Dispose()
    {
        Remove();
        DestroyFrames();
        if (_appIcon != 0) DestroyIcon(_appIcon);
        _appIcon = 0;
    }

    // ------------------------------------------------------------------ Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public nint hIcon;
        public fixed char szTip[128];
        public uint dwState, dwStateMask;
        public fixed char szInfo[256];
        public uint uVersion; // also uTimeout
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public uint xHotspot, yHotspot;
        public nint hbmMask, hbmColor;
    }

    [LibraryImport("shell32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint message, NOTIFYICONDATAW* data);

    [LibraryImport("user32.dll")]
    private static partial nint FindWindowW(char* className, char* windowName);

    private const uint ImageIcon = 1, LrShared = 0x8000;

    [LibraryImport("user32.dll")]
    private static partial nint LoadImageW(nint instance, nint name, uint type, int cx, int cy, uint flags);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetricsForDpi(int index, uint dpi);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("user32.dll")]
    private static partial nint CreateIconIndirect(ICONINFO* info);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint dc, BITMAPINFOHEADER* info, uint usage, out void* bits, nint section, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateBitmap(int width, int height, uint planes, uint bitCount, void* bits);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);
}
