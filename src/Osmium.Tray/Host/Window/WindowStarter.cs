using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Osmium.Desktop.Link;

namespace Osmium.Tray.Host.Window;

/// <summary>
/// Starts <c>Osmium.Window.exe</c> from the program folder and nothing else (<see cref="ProgramStarter"/>: the whole-path
/// rule, the file held open until the start, no search, no inherited handles), and keeps its handle. Only the link's
/// name is passed, never a secret.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowStarter(IReadOnlyList<string>? selfTestArgs = null) : IWindowStarter
{
    /// <summary>The switch that asks for self-test mode (honoured only when the tray's handshake says self-test).</summary>
    public const string SelfTestSwitch = "--selftest-window";

    public IWindowProcess? Start(string linkName, LinkMode mode)
    {
        var started = mode == LinkMode.SelfTest
            ? ProgramStarter.Start(ProgramFiles.Window, ["--link", linkName, SelfTestSwitch, .. selfTestArgs ?? []])
            : ProgramStarter.Start(ProgramFiles.Window, "--link", linkName);
        return started is null ? null : new WindowProcess(started.Handle, started.Id);
    }

    public IWindowProcess? Attach(int processId)
    {
        nint handle = OpenProcess(Synchronize | ProcessTerminate | ProcessQueryLimitedInformation, false, (uint)processId);
        return handle == 0 ? null : new WindowProcess(new SafeProcessHandle(handle, ownsHandle: true), processId);
    }

    public void AllowForeground(int processId)
    {
        if (!AllowSetForegroundWindow(processId)) AppLog.Info($"The foreground right was not passed to the window ({Marshal.GetLastPInvokeError()}).");
    }

    /// <summary>A kept process handle: its end is awaited on the thread pool, and it can be ended.</summary>
    private sealed class WindowProcess : IWindowProcess
    {
        private readonly SafeProcessHandle _handle;
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly RegisteredWaitHandle _wait;
        private readonly ManualResetEvent _event;

        public WindowProcess(SafeProcessHandle handle, int id)
        {
            _handle = handle;
            Id = id;
            _event = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(handle.DangerousGetHandle(), ownsHandle: false) };
            _wait = ThreadPool.RegisterWaitForSingleObject(_event, (_, _) => _exited.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        }

        public int Id { get; }
        public Task Exited => _exited.Task;

        public void Terminate()
        {
            if (!_handle.IsClosed && !_exited.Task.IsCompleted) TerminateProcess(_handle, 1);
        }

        public void Dispose()
        {
            _wait.Unregister(null);
            _event.Dispose();
            _handle.Dispose();
        }
    }

    private const uint Synchronize = 0x100000, ProcessTerminate = 0x1, ProcessQueryLimitedInformation = 0x1000;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
