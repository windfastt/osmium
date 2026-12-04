using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Osmium.Ui.SelfTest;

/// <summary>
/// The self-test's captures of real windows on Windows: <c>PrintWindow</c> with full content of the window's handle
/// (DWM renders the frame and the GPU-drawn client), cropped to the client area, to a control inside it, or to the
/// visible frame (for the <c>chrome-*</c> shots, without the invisible resize borders). When the print comes back
/// empty (all black), the window is brought to the front and copied from the screen instead. Written as PNG.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class Capture
{
    /// <summary>What a capture covers.</summary>
    public enum Area { Client, Frame }

    /// <summary>Captures <paramref name="control"/> (a window's client area, or a control inside it) or, with
    /// <see cref="Area.Frame"/>, its window's visible frame; writes the PNG and returns its pixel size, or null with
    /// <paramref name="problem"/> set.</summary>
    public static (int W, int H)? Shoot(Control control, string path, Area area, out string? problem)
    {
        problem = null;
        if (TopLevel.GetTopLevel(control) is not Window window || window.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == 0)
        {
            problem = "the control is not in an open window";
            return null;
        }
        if (!GetWindowRect(hwnd, out var outer)) { problem = "the window has no rectangle"; return null; }
        int ow = outer.Right - outer.Left, oh = outer.Bottom - outer.Top;
        if (ow <= 0 || oh <= 0) { problem = "the window has no size"; return null; }

        // The part to keep, in window coordinates.
        RECT keep;
        if (area == Area.Frame)
        {
            keep = DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out var frame, Marshal.SizeOf<RECT>()) >= 0 ? frame : outer;
            keep = new RECT { Left = keep.Left - outer.Left, Top = keep.Top - outer.Top, Right = keep.Right - outer.Left, Bottom = keep.Bottom - outer.Top };
        }
        else
        {
            GetClientRect(hwnd, out var client);
            var origin = new POINT();
            ClientToScreen(hwnd, ref origin);
            int cx = origin.X - outer.Left, cy = origin.Y - outer.Top;
            keep = new RECT { Left = cx, Top = cy, Right = cx + client.Right, Bottom = cy + client.Bottom };
            if (!ReferenceEquals(control, window) && control.TranslatePoint(default, window) is { } at)
            {
                double s = window.RenderScaling;
                int x = cx + (int)Math.Round(at.X * s), y = cy + (int)Math.Round(at.Y * s);
                keep = new RECT { Left = x, Top = y, Right = x + (int)Math.Round(control.Bounds.Width * s), Bottom = y + (int)Math.Round(control.Bounds.Height * s) };
            }
        }
        keep = new RECT { Left = Math.Max(0, keep.Left), Top = Math.Max(0, keep.Top), Right = Math.Min(ow, keep.Right), Bottom = Math.Min(oh, keep.Bottom) };
        int w = keep.Right - keep.Left, h = keep.Bottom - keep.Top;
        if (w <= 0 || h <= 0) { problem = "the area to capture is empty"; return null; }

        var pixels = Print(hwnd, ow, oh);
        if (pixels is null || Blank(pixels))
        {
            SetForegroundWindow(hwnd);
            Thread.Sleep(300);
            pixels = Screen(outer.Left, outer.Top, ow, oh);
            if (pixels is null) { problem = "neither PrintWindow nor a screen copy worked"; return null; }
        }
        var cropped = new uint[w * h];
        for (int y = 0; y < h; y++)
            Array.Copy(pixels, (keep.Top + y) * ow + keep.Left, cropped, y * w, w);
        Save(cropped, w, h, path);
        return (w, h);
    }

    /// <summary>Writes opaque BGRA pixels as a PNG.</summary>
    private static unsafe void Save(uint[] pixels, int w, int h, string path)
    {
        using var bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = bitmap.Lock())
            for (int y = 0; y < h; y++)
                pixels.AsSpan(y * w, w).CopyTo(new Span<uint>((byte*)fb.Address + y * fb.RowBytes, w));
        bitmap.Save(path, PngBitmapEncoderOptions.Default);
    }

    private static bool Blank(uint[] pixels) => pixels.All(p => (p & 0xFFFFFF) == 0);

    private static uint[]? Print(nint hwnd, int w, int h) =>
        Draw(w, h, dc => PrintWindow(hwnd, dc, 2 /* PW_RENDERFULLCONTENT */));

    private static uint[]? Screen(int x, int y, int w, int h)
    {
        nint screen = GetDC(0);
        if (screen == 0) return null;
        try { return Draw(w, h, dc => BitBlt(dc, 0, 0, w, h, screen, x, y, 0x00CC0020 /* SRCCOPY */ | 0x40000000 /* CAPTUREBLT */)); }
        finally { ReleaseDC(0, screen); }
    }

    /// <summary>Runs <paramref name="draw"/> into a top-down 32-bpp DIB and returns its pixels, opaque.</summary>
    private static unsafe uint[]? Draw(int w, int h, Func<nint, bool> draw)
    {
        nint screen = GetDC(0);
        nint dc = CreateCompatibleDC(screen);
        ReleaseDC(0, screen);
        if (dc == 0) return null;
        var info = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        nint bitmap = CreateDIBSection(dc, ref info, 0, out nint bits, 0, 0);
        try
        {
            if (bitmap == 0) return null;
            nint old = SelectObject(dc, bitmap);
            bool ok = draw(dc);
            SelectObject(dc, old);
            if (!ok) return null;
            var pixels = new uint[w * h];
            new ReadOnlySpan<uint>((void*)bits, w * h).CopyTo(pixels);
            for (int i = 0; i < pixels.Length; i++) pixels[i] |= 0xFF000000u;
            return pixels;
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    /// <summary>This process's GDI and USER handle counts.</summary>
    public static (uint Gdi, uint User) Handles()
    {
        nint me = GetCurrentProcess();
        return (GetGuiResources(me, 0), GetGuiResources(me, 1));
    }

    /// <summary>Cancels the first file dialog of this process that shows within <paramref name="timeout"/>; true when
    /// one was found (it then closes as if Cancel was pressed).</summary>
    public static bool CancelFileDialog(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        uint me = (uint)Environment.ProcessId;
        while (DateTime.UtcNow < until)
        {
            nint w = 0;
            while ((w = FindWindowExW(0, w, "#32770", null)) != 0)
                if (IsWindowVisible(w) && GetWindowThreadProcessId(w, out uint pid) != 0 && pid == me)
                {
                    Thread.Sleep(300);
                    PostMessageW(w, 0x0111 /* WM_COMMAND */, 2 /* IDCANCEL */, 0);
                    return true;
                }
            Thread.Sleep(100);
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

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

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, out RECT rect);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(nint hwnd, out RECT rect);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClientToScreen(nint hwnd, ref POINT point);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PrintWindow(nint hwnd, nint dc, uint flags);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);
    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint hwnd);
    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint hwnd, nint dc);
    [LibraryImport("user32.dll")]
    private static partial uint GetGuiResources(nint process, uint flags);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowExW(nint parent, nint after, string? className, string? title);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint hwnd);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint message, nuint wParam, nint lParam);
    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();
    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(nint hwnd, int attribute, out RECT value, int size);
    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint dc, ref BITMAPINFOHEADER info, uint usage, out nint bits, nint section, uint offset);
    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint dc, nint obj);
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BitBlt(nint dc, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint dc);
}
