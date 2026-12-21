using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Osmium.Desktop.Link;
using Osmium.Tray.Host;
using Osmium.Tray.Host.Tray;
using Osmium.Tray.Host.Window;
using Osmium.Tray.Platform;

namespace Osmium.Tray.SelfTest;

/// <summary>
/// The tray process's half of <c>Osmium.App.exe --selftest-ui &lt;dir&gt; [dark]</c>: it answers the window harness's
/// requests (its own shots and figures), and after the hand-over runs the queued tray checks and the Recycle Bin checks
/// (<see cref="RecycleSteps"/>), appends their lines to the self-test log and ends Osmium with the run's result. A
/// window process that ends without handing over, or a run that takes longer than <see cref="Deadline"/>, fails the
/// run.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class TraySelfTest
{
    public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(25);

    private readonly string _outDir;
    private readonly bool _dark;
    private readonly ITrayLoop _loop;
    private readonly nint _trayWindow;
    private TrayHost? _host;
    private WindowLauncher? _launcher;
    private IDisposable? _watch;
    private DateTime _started;
    private bool _sawWindow, _handedOver, _finishing;
    private int _windowFailures;
    private List<string> _checks = [];
    private readonly List<string> _lines = [];

    public TraySelfTest(string outDir, bool dark, ITrayLoop loop, nint trayWindow)
    {
        _outDir = Path.GetFullPath(outDir);
        _dark = dark;
        _loop = loop;
        _trayWindow = trayWindow;
    }

    /// <summary>The process's exit code: 0 when neither process failed a step.</summary>
    public int ExitCode { get; private set; } = 1;

    /// <summary>Starts watching the run (on the tray thread, after the host has started).</summary>
    public void Start(TrayHost host, WindowLauncher launcher)
    {
        _host = host;
        _launcher = launcher;
        _started = _loop.Now;
        Directory.CreateDirectory(_outDir);
        TraySteps.Line = _lines.Add;
        TraySteps.WindowProcess = () => _launcher?.State == WindowState.Connected ? _launcher.ProcessId : 0;
        TraySteps.ClipboardFiles = ClipboardFiles;
        _watch = _loop.Every(TimeSpan.FromMilliseconds(500), Watch);
        AppLog.Info($"Self-test: output in {_outDir} ({(_dark ? "dark" : "light")})");
    }

    private void Watch()
    {
        if (_finishing || _launcher is null) return;
        if (_launcher.State == WindowState.Connected) _sawWindow = true;
        if (_loop.Now - _started > Deadline)
        {
            _lines.Add($"FAIL  the self-test did not end within {Deadline.TotalMinutes:0} minutes");
            _ = FinishAsync();
        }
        else if (_sawWindow && !_handedOver && _launcher.State == WindowState.NotRunning)
        {
            _lines.Add("FAIL  the window process ended before its harness handed over");
            _ = FinishAsync();
        }
    }

    /// <summary>Answers one of the harness's requests (on the tray thread).</summary>
    public LinkMessage Handle(SelfTestRequest r)
    {
        switch (r.Action)
        {
            case "shoot-tray-menu":
                return Shot(r.Data, ShootMenu);
            case "shoot-tray-frames":
                return Shot(r.Data, ShootFrames);
            case "tray-stats":
                return new TextReply(Stats());
            case "hand-over":
                var lines = (r.Data ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                _windowFailures = lines.Length > 0 && int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 1;
                _checks = [.. lines.Skip(1)];
                _handedOver = true;
                _loop.Post(() => _ = FinishAsync());
                return new Done();
            default:
                return new Failed("The tray process does not know the self-test request " + r.Action + ".");
        }
    }

    private LinkMessage Shot(string? file, Func<string, (int W, int H)?> shoot)
    {
        if (file is null || !ValidName(file))
            return new Failed("The shot's name is not valid.");
        var size = shoot(Path.Combine(_outDir, file));
        return size is { } s ? new TextReply(string.Create(CultureInfo.InvariantCulture, $"{s.W} {s.H}")) : new Failed("The tray's shot failed; the log says why.");
    }

    /// <summary>A shot's file name as the screenshot tools take it: lower-case words joined by hyphens, ".png".</summary>
    internal static bool ValidName(string file)
    {
        if (!file.EndsWith(".png", StringComparison.Ordinal)) return false;
        string stem = file[..^4];
        return stem.Length is > 0 and <= 64 && stem.Split('-').All(w => w.Length > 0 && w.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9')));
    }

    /// <summary>The tray process's private bytes (after a compacting collection) and its GDI and USER handles.</summary>
    private static string Stats()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        using var me = Process.GetCurrentProcess();
        return string.Create(CultureInfo.InvariantCulture,
            $"private={me.PrivateMemorySize64} gdi={GetGuiResources(me.Handle, 0)} user={GetGuiResources(me.Handle, 1)}");
    }

    // ------------------------------------------------------------------ the end of the run

    private async Task FinishAsync()
    {
        if (_finishing || _launcher is null || _host is null) return;
        _finishing = true;
        _lines.Insert(0, "note  --- the tray process's checks");
        // Checks that need the window process alive run first; then the process must be gone.
        foreach (var c in _checks.Where(c => c.StartsWith(nameof(TraySteps.KillWindowWithPendingQuestion), StringComparison.Ordinal)))
        {
            TraySteps.Run(c);
            await WaitGoneAsync(TimeSpan.FromSeconds(20));
            if (_launcher.State != WindowState.NotRunning) _lines.Add("FAIL  the window process did not end");
            else if (AppLog.Snapshot().Any(e => e.Message.StartsWith("Osmium's window closed unexpectedly", StringComparison.Ordinal)))
                _lines.Add("ok    the window's crash was logged and its pending question got its safe answer");
            else _lines.Add("FAIL  the window's crash was not logged");
        }
        await WaitGoneAsync(TimeSpan.FromSeconds(60));
        if (_launcher.State != WindowState.NotRunning) _lines.Add("FAIL  the window process did not exit after the hand-over");
        foreach (var c in _checks.Where(c => !c.StartsWith(nameof(TraySteps.KillWindowWithPendingQuestion), StringComparison.Ordinal)))
        {
            try { TraySteps.Run(c); }
            catch (Exception e) when (e is not OutOfMemoryException) { _lines.Add($"FAIL  {c}: {e.Message}"); }
        }
        // The Recycle Bin through the real shell, alone and from a compression job (in a temporary folder of their own;
        // what they move goes to this machine's Recycle Bin).
        await RecycleSteps.RunAsync(_host, _lines.Add);
        string stats = Stats();
        _lines.Add("note  tray process alone after the run: " + stats);
        int trayFailures = _lines.Count(l => l.StartsWith("FAIL", StringComparison.Ordinal));
        ExitCode = _handedOver && _windowFailures == 0 && trayFailures == 0 ? 0 : 1;
        try { File.AppendAllLines(Path.Combine(_outDir, _dark ? "selftest-dark.log" : "selftest.log"), _lines); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Error("Self-test: the log could not be written: " + e.Message); }
        foreach (var l in _lines) AppLog.Info("Self-test: " + l);
        _watch?.Dispose();
        TraySteps.Line = null;
        TraySteps.WindowProcess = null;
        TraySteps.ClipboardFiles = null;
        await _host.ExitAppAsync(confirm: false);
    }

    private async Task WaitGoneAsync(TimeSpan timeout)
    {
        var until = _loop.Now + timeout;
        while (_launcher!.State != WindowState.NotRunning && _loop.Now < until) await Task.Delay(100);
    }

    // ------------------------------------------------------------------ the tray's shots

    /// <summary>The progress ring's frames in a strip (0 to 100 %, then paused and failed at 50 %) at 32 px.</summary>
    private (int, int)? ShootFrames(string path)
    {
        const int size = 32, gap = 8;
        var frames = new List<uint[]>();
        foreach (int b in new[] { 0, 6, 12, 19, 25 }) frames.Add(RingRasteriser.Draw(size, b, paused: false, failed: false, lightTaskbar: !_dark));
        frames.Add(RingRasteriser.Draw(size, 12, paused: true, failed: false, lightTaskbar: !_dark));
        frames.Add(RingRasteriser.Draw(size, 12, paused: false, failed: true, lightTaskbar: !_dark));
        int w = gap + frames.Count * (size + gap), h = size + 2 * gap;
        var strip = new uint[w * h];
        Array.Fill(strip, RingRasteriser.Token(Desktop.Theming.ColorToken.Page, _dark));
        for (int i = 0; i < frames.Count; i++)
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    uint p = frames[i][y * size + x];
                    int o = (gap + y) * w + gap + i * (size + gap) + x;
                    strip[o] = Over(p, strip[o]);
                }
        File.WriteAllBytes(path, Png.Encode(w, h, strip));
        return (w, h);
    }

    /// <summary>Premultiplied <paramref name="top"/> over the opaque <paramref name="bottom"/>.</summary>
    private static uint Over(uint top, uint bottom)
    {
        uint a = top >> 24, inv = 255 - a;
        uint Ch(int shift) => Math.Min(255u, ((top >> shift) & 0xFF) + (((bottom >> shift) & 0xFF) * inv + 127) / 255);
        return 0xFF000000u | (Ch(16) << 16) | (Ch(8) << 8) | Ch(0);
    }

    /// <summary>Opens the notification-area menu as a right-click on the icon would, captures the menu window from the
    /// screen on another thread, and closes it with Esc.</summary>
    private (int, int)? ShootMenu(string path)
    {
        (int W, int H)? size = null;
        string? problem = null;
        var shooter = new Thread(() =>
        {
            try
            {
                nint menu = 0;
                var until = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < until && (menu = OwnMenuWindow()) == 0) Thread.Sleep(50);
                if (menu == 0) { problem = "the menu did not open"; return; }
                Thread.Sleep(400); // the menu's fade-in
                if (!GetWindowRect(menu, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) { problem = "the menu has no size"; return; }
                var pixels = CaptureScreen(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                if (pixels is null) { problem = "the screen could not be copied"; return; }
                File.WriteAllBytes(path, Png.Encode(r.Right - r.Left, r.Bottom - r.Top, pixels));
                size = (r.Right - r.Left, r.Bottom - r.Top);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { problem = e.Message; }
            finally { CloseMenu(); }
        }) { IsBackground = true, Name = "self-test menu shot" };
        shooter.Start();
        var area = WorkArea();
        ((ITrayEvents)_host!).OnIconMenu(area.Right - 8, area.Bottom - 8); // returns when the menu has closed
        if (!shooter.Join(TimeSpan.FromSeconds(15))) problem ??= "the capture did not finish";
        if (problem is not null) AppLog.Warn("Self-test: the tray menu's shot failed: " + problem);
        return size;
    }

    private void CloseMenu()
    {
        nint menu = OwnMenuWindow();
        if (menu == 0) return;
        PostMessageW(menu, 0x0100 /* WM_KEYDOWN */, 0x1B /* VK_ESCAPE */, 0);
        for (int i = 0; i < 30 && OwnMenuWindow() != 0; i++) Thread.Sleep(100);
        if (OwnMenuWindow() != 0) PostMessageW(_trayWindow, 0x001F /* WM_CANCELMODE */, 0, 0);
    }

    /// <summary>A visible popup-menu window of this process, or 0.</summary>
    private static nint OwnMenuWindow()
    {
        nint w = 0;
        uint me = (uint)Environment.ProcessId;
        while ((w = FindWindowExW(0, w, "#32768", null)) != 0)
            if (IsWindowVisible(w) && GetWindowThreadProcessId(w, out uint pid) != 0 && pid == me) return w;
        return 0;
    }

    private static RECT WorkArea()
    {
        var r = new RECT();
        if (!SystemParametersInfoW(0x0030 /* SPI_GETWORKAREA */, 0, ref r, 0)) r = new RECT { Right = 1024, Bottom = 768 };
        return r;
    }

    /// <summary>The screen's pixels in a rectangle, opaque 0xAARRGGBB rows from the top; null when the copy failed.</summary>
    private static unsafe uint[]? CaptureScreen(int x, int y, int w, int h)
    {
        nint screen = GetDC(0);
        if (screen == 0) return null;
        nint dc = CreateCompatibleDC(screen);
        var info = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        nint bitmap = CreateDIBSection(dc, ref info, 0, out nint bits, 0, 0);
        try
        {
            if (dc == 0 || bitmap == 0) return null;
            nint old = SelectObject(dc, bitmap);
            bool ok = BitBlt(dc, 0, 0, w, h, screen, x, y, 0x00CC0020 /* SRCCOPY */ | 0x40000000 /* CAPTUREBLT */);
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
            if (dc != 0) DeleteDC(dc);
            ReleaseDC(0, screen);
        }
    }

    /// <summary>The file names on the clipboard (CF_HDROP), or null when it holds none or cannot be opened.</summary>
    private static unsafe IReadOnlyList<string>? ClipboardFiles()
    {
        if (!OpenClipboard(0)) return null;
        try
        {
            nint drop = GetClipboardData(15 /* CF_HDROP */);
            if (drop == 0) return null;
            uint count = DragQueryFileW(drop, 0xFFFFFFFF, null, 0);
            var files = new List<string>();
            var buffer = new char[32768];
            for (uint i = 0; i < count; i++)
                fixed (char* b = buffer)
                {
                    uint n = DragQueryFileW(drop, i, b, (uint)buffer.Length);
                    files.Add(new string(b, 0, (int)n));
                }
            return files;
        }
        finally { CloseClipboard(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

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

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowExW(nint parent, nint after, string? className, string? title);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint hwnd);
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, out RECT rect);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfoW(uint action, uint param, ref RECT value, uint winIni);
    [LibraryImport("user32.dll")]
    private static partial uint GetGuiResources(nint process, uint flags);
    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint hwnd);
    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint hwnd, nint dc);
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
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint owner);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();
    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);
    [LibraryImport("shell32.dll")]
    private static unsafe partial uint DragQueryFileW(nint drop, uint index, char* file, uint length);
}
