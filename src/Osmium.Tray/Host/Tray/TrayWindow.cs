using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Osmium.Desktop.Link;

namespace Osmium.Tray.Host.Tray;

/// <summary>
/// The tray process's one window: hidden and top-level (<c>WS_POPUP</c> with <c>WS_EX_TOOLWINDOW</c>; never shown,
/// never in the taskbar or Alt+Tab). Not a message-only window: those get no broadcasts, so <c>TaskbarCreated</c>,
/// <c>WM_SETTINGCHANGE</c> and the end of the session would never arrive. It owns the icon and the menu, and it is the
/// tray's thread (<see cref="ITrayLoop"/>): posted work runs from a private message, drained in order, and timers are
/// <c>SetTimer</c> timers on it. Its messages reach the host through <see cref="TrayMessages.Dispatch"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class TrayWindow : SynchronizationContext, ITrayLoop, IDisposable
{
    private const uint WS_POPUP = 0x80000000, WS_EX_TOOLWINDOW = 0x00000080, MSGFLT_ALLOW = 1;
    private static TrayWindow? _current;

    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _posted = new();
    private readonly Dictionary<nuint, Timer> _timers = [];
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private readonly uint _taskbarCreated;
    private nuint _nextTimer = 1;
    private ITrayEvents? _events;

    /// <summary>Creates the window on the calling thread, which becomes the tray's thread, and installs itself as that
    /// thread's synchronisation context.</summary>
    public TrayWindow()
    {
        if (_current is not null) throw new InvalidOperationException("The tray has one window.");
        _current = this;
        nint instance = GetModuleHandleW(null);
        fixed (char* name = "Osmium.Tray")
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &WindowProc,
                hInstance = instance,
                lpszClassName = name,
            };
            if (RegisterClassExW(&wc) == 0) throw new InvalidOperationException($"The tray window's class could not be registered ({Marshal.GetLastPInvokeError()}).");
            fixed (char* title = "Osmium")
                Handle = CreateWindowExW(WS_EX_TOOLWINDOW, name, title, WS_POPUP, 0, 0, 0, 0, 0, 0, instance, 0);
        }
        if (Handle == 0) throw new InvalidOperationException($"The tray window could not be created ({Marshal.GetLastPInvokeError()}).");
        fixed (char* taskbar = "TaskbarCreated") _taskbarCreated = RegisterWindowMessageW(taskbar);
        // Elevated, UIPI would drop Explorer's TaskbarCreated: let exactly that message in, no other.
        if (_taskbarCreated != 0) ChangeWindowMessageFilterEx(Handle, _taskbarCreated, MSGFLT_ALLOW, 0);
        SetSynchronizationContext(this);
    }

    /// <summary>The window's handle (the icon's owner, the menu's owner).</summary>
    public nint Handle { get; }

    /// <summary>Where the window's messages go (the host).</summary>
    public void Attach(ITrayEvents events) => _events = events;

    // ------------------------------------------------------------------ ITrayLoop

    public SynchronizationContext Context => this;
    public bool IsLoopThread => Environment.CurrentManagedThreadId == _thread;
    public DateTime Now => DateTime.UtcNow;

    public override void Post(SendOrPostCallback d, object? state)
    {
        _posted.Enqueue((d, state));
        PostMessageW(Handle, TrayMessages.RunPosted, 0, 0);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (IsLoopThread) { d(state); return; }
        using var done = new ManualResetEventSlim();
        Exception? error = null;
        Post(_ =>
        {
            try { d(state); }
            catch (Exception e) { error = e; }
            finally { done.Set(); }
        }, null);
        done.Wait();
        if (error is not null) throw new InvalidOperationException("Work sent to the tray's thread failed.", error);
    }

    public override SynchronizationContext CreateCopy() => this;

    public void Post(Action action) => Post(_ => action(), null);

    public IDisposable Every(TimeSpan interval, Action tick) => Start(interval, tick, once: false);

    public IDisposable After(TimeSpan delay, Action action) => Start(delay, action, once: true);

    private Timer Start(TimeSpan interval, Action action, bool once)
    {
        if (!IsLoopThread) throw new InvalidOperationException("Timers are started on the tray's thread.");
        var t = new Timer(this, _nextTimer++, action, once);
        _timers[t.Id] = t;
        SetTimer(Handle, t.Id, (uint)Math.Clamp(interval.TotalMilliseconds, 10, int.MaxValue), 0);
        return t;
    }

    public void Quit()
    {
        if (IsLoopThread) PostQuitMessage(0);
        else Post(() => PostQuitMessage(0));
    }

    /// <summary>Runs the message loop until <see cref="Quit"/>.</summary>
    public void Run()
    {
        MSG msg;
        while (GetMessageW(&msg, 0, 0, 0) > 0)
        {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }

    private sealed class Timer(TrayWindow owner, nuint id, Action action, bool once) : IDisposable
    {
        public nuint Id => id;
        public Action Action => action;
        public bool Once => once;

        public void Dispose()
        {
            if (owner._timers.Remove(id)) KillTimer(owner.Handle, id);
        }
    }

    // ------------------------------------------------------------------ the window procedure

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WindowProc(nint hwnd, uint message, nuint wParam, nint lParam)
    {
        try
        {
            if (_current is { } w && w.Handle == hwnd && w.Handle != 0 && w.OnMessage(message, wParam, lParam) is { } handled) return handled;
        }
        catch (Exception e)
        {
            // Nothing may cross back into Windows: logged, and the message gets Windows' default handling.
            AppLog.Error("tray window: " + e);
        }
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private nint? OnMessage(uint message, nuint wParam, nint lParam)
    {
        switch (message)
        {
            case TrayMessages.RunPosted:
                while (_posted.TryDequeue(out var item))
                {
                    try { item.Callback(item.State); }
                    catch (Exception e) when (e is not OutOfMemoryException) { AppLog.Error("tray: " + e); }
                }
                return 0;
            case TrayMessages.WM_TIMER:
                if (_timers.TryGetValue(wParam, out var t))
                {
                    if (t.Once) t.Dispose();
                    try { t.Action(); }
                    catch (Exception e) when (e is not OutOfMemoryException) { AppLog.Error("tray timer: " + e); }
                }
                return 0;
        }
        if (_events is null) return null;
        string? setting = message == TrayMessages.WM_SETTINGCHANGE && lParam != 0 ? new string((char*)lParam) : null;
        return TrayMessages.Dispatch(_events, message, wParam, lParam, _taskbarCreated, setting);
    }

    public void Dispose()
    {
        foreach (var t in _timers.Values.ToList()) t.Dispose();
        if (Handle != 0) DestroyWindow(Handle);
        _current = null;
    }

    // ------------------------------------------------------------------ Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public char* lpszMenuName, lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public int x, y, lPrivate;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial ushort RegisterClassExW(WNDCLASSEXW* wc);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint CreateWindowExW(uint exStyle, char* className, char* title, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint hwnd, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial uint RegisterWindowMessageW(char* name);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeWindowMessageFilterEx(nint hwnd, uint message, uint action, nint changeFilterStruct);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hwnd, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int exitCode);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(MSG* msg, nint hwnd, uint min, uint max);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(MSG* msg);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(MSG* msg);

    [LibraryImport("user32.dll")]
    private static partial nuint SetTimer(nint hwnd, nuint id, uint elapse, nint timerProc);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool KillTimer(nint hwnd, nuint id);
}
