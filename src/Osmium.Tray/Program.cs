using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using Osmium.Core.Serialization;
using Osmium.Desktop.Ipc;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Shell;
using Osmium.Desktop.Watch;
using Osmium.Tray.Host;
using Osmium.Tray.Host.Tray;
using Osmium.Tray.Host.Window;
using Osmium.Tray.Platform;

[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(
    System.Runtime.InteropServices.DllImportSearchPath.ApplicationDirectory | System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace Osmium.Tray;

/// <summary>
/// <c>Osmium.App.exe</c>, the tray process: the same arguments and exit codes as the app it replaces. A second process
/// forwards its command to the running one and exits (0, or 2 when nothing answered); <c>--register</c> and
/// <c>--unregister</c> change the Explorer integration; <c>--quit</c> ends a running Osmium (or a window process left
/// after a crash); otherwise this process becomes the tray host on its own Win32 message loop.
/// <c>--selftest-aot-parity &lt;file&gt; [archives…]</c> writes the parity document (it reads and writes nothing of the
/// user's). <c>--selftest-ui &lt;dir&gt; [dark]</c> runs the self-test in both processes, isolated from any Osmium the user
/// runs (its own pipes, no mutex, every data folder under &lt;dir&gt;), and exits with 0 when no step failed; with
/// <c>--probe &lt;page&gt;</c> the window shows that page (<c>shell</c>: the shell and the kit) for the accessibility probe
/// instead, and waits until the probe ends both processes.
/// </summary>
internal static class Program
{
    public const string AppUserModelId = "Osmium.Desktop";

    /// <summary>The installer's sentinel (<c>CheckForMutexes</c>, <c>StopRunning</c>); both processes hold it.</summary>
    public const string Sentinel = "Osmium.App.Running";

    /// <summary>The log line for a settings load that used the defaults: the store's own words, which say whether the
    /// file was damaged or only unreadable (and left as it is) and whether a copy was kept; null when it loaded.</summary>
    internal static string? SettingsProblem(SettingsStore store) => store.LastError is { } error ? "settings: " + error : null;

    [STAThread]
    private static int Main(string[] args)
    {
        // First of all: restrict where native libraries load from (no other code has run yet).
        bool restricted = Desktop.NativeLoading.Restrict();
        if (args.Length >= 2 && args[0] == "--selftest-aot-parity")
            return AotParity.RunAsync(args[1], (w, work) => CoreParity.WriteAsync(w, work, args[2..], CancellationToken.None)).GetAwaiter().GetResult();
        var cmd = AppCommand.Parse(args);
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Osmium runs on Windows.");
            return 1;
        }
        if (!restricted) AppLog.Warn("The library search order could not be restricted.");
        return Run(cmd);
    }

    /// <summary>The message a second process forwards to the running one, as today.</summary>
    internal static IpcMessage ForwardMessage(AppCommand cmd) => cmd.Kind switch
    {
        "quit" => new IpcMessage { Type = "quit" },
        "invoke" => new IpcMessage { Verb = cmd.Verb, Profile = cmd.Profile, Args = cmd.Paths ?? [], Cwd = Environment.CurrentDirectory },
        "tray" => new IpcMessage { Type = "ping" },
        _ => new IpcMessage { Type = "show" },
    };

    /// <summary>Logs a start step before it runs, so the log shows where a start stops.</summary>
    private static void Step(string what) => AppLog.Info("start: " + what);

    [SupportedOSPlatform("windows")]
    private static int Run(AppCommand cmd)
    {
        Step($"{cmd.Kind}, Windows {Environment.OSVersion.Version}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}; delay-loaded libraries from System32: {string.Join(", ", Desktop.NativeLoading.DelayLoaded)}");
        Step("taskbar identity");
        try { Native.SetCurrentProcessExplicitAppUserModelID(AppUserModelId); } catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { }

        switch (cmd.Kind)
        {
            case "register":
                return Registration.Apply(cmd.Scope, cmd.Features, new SettingsStore(AppPaths.SettingsFile).Load().Integration.QuickProfiles);
            case "unregister":
                return Registration.Remove(cmd.Scope);
        }

        bool selfTest = cmd.Kind == "selftest";
        string user = UserKey();
        int session = Process.GetCurrentProcess().SessionId;
        string pipe, link;
        Mutex? single = null, running = null;
        if (selfTest)
        {
            // Isolated from any Osmium the user runs: its own pipes and data folders, and neither mutex.
            var run = Guid.NewGuid();
            pipe = $"Osmium.SelfTest.{run:N}";
            link = LinkProtocol.SelfTestPipeName(run);
            AppPaths.Override = Path.Combine(Path.GetFullPath(cmd.Arg ?? "selftest"), "data");
        }
        else
        {
            pipe = IpcProtocol.PipeName(user, session);
            link = LinkProtocol.PipeName(user, session);
            Step("single-instance mutex");
            single = new Mutex(true, $@"Local\Osmium.App.{user}", out bool primary);
            if (!primary) primary = TakeAbandoned(single);
            if (!primary)
            {
                // Explorer started this process with the right to take the foreground: hand it to the running instance
                // (and only to it), or the window or password prompt it opens stays behind Explorer.
                bool ok = IpcProtocol.ForwardAsync(pipe, ForwardMessage(cmd), TimeSpan.FromSeconds(10),
                    connected: pid => { if (pid != 0) Native.AllowSetForegroundWindow(pid); }).GetAwaiter().GetResult();
                single.Dispose();
                return ok ? 0 : 2;
            }
            if (cmd.Kind == "quit")
            {
                // No tray process runs; a window process may (after a crash): end it as --quit ends Osmium.
                QuitWindowAlone(link);
                single.Dispose();
                return 0;
            }
            Step("the installer's sentinel");
            running = new Mutex(false, Sentinel);
        }

        LogFile.Install(); // also writes the steps so far
        Step("module check");
        ModuleCheck.CheckThisProcess(trayProcess: true);
        Step("settings");
        bool dark = selfTest && cmd.Paths?.Contains("dark", StringComparer.OrdinalIgnoreCase) == true;
        if (selfTest && !File.Exists(AppPaths.SettingsFile))
        {
            // The run's own settings: its theme, whatever Windows uses.
            var initial = new OsmiumSettings();
            initial.General.Theme = dark ? ThemeMode.Dark : ThemeMode.Light;
            Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.SettingsFile)!);
            new SettingsStore(AppPaths.SettingsFile).Save(initial);
        }
        var store = new SettingsStore(AppPaths.SettingsFile);
        var settings = store.Load();
        if (SettingsProblem(store) is { } problem) AppLog.Warn(problem);

        Step("COM");
        _ = Native.CoInitializeEx(0, 0x2); // apartment-threaded: the shell's calls (Explorer, the Recycle Bin)
        Step("the hidden tray window");
        using var window = new TrayWindow();
        Step("the notification-area icon and the platform");
        using var icon = new NotifyIcon(window);
        var platform = new WindowsPlatform(window);
        var mode = selfTest ? LinkMode.SelfTest : LinkMode.Normal;
        Step("the link's server");
        string outDir = Path.GetFullPath(cmd.Arg ?? "selftest");
        var selfTestRun = selfTest ? new SelfTest.TraySelfTest(outDir, dark, window, window.Handle) : null;
        // "--probe <page>": the accessibility probe's run; the window shows the page (or the shell and the kit) and waits.
        int probeAt = cmd.Paths is { } extra ? Array.FindIndex(extra, a => a == "--probe") : -1;
        string? probe = probeAt >= 0 && probeAt + 1 < cmd.Paths!.Length ? cmd.Paths[probeAt + 1] : null;
        var starter = new WindowStarter(selfTest
            ? ["--selftest-out", outDir, .. dark ? new[] { "--selftest-dark" } : [], .. probe is null ? [] : new[] { "--selftest-probe", probe }]
            : null);
        var launcher = new WindowLauncher(window, starter, new PipeLinkListener(link, mode), mode);
        TrayHost? host = null;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            RecordFatal(e.ExceptionObject);
            host?.HideIcon();
            if (Environment.UserInteractive && Environment.GetEnvironmentVariable("CI") is null)
                Native.MessageBox(0, (e.ExceptionObject as Exception)?.Message ?? "An unexpected error occurred.", "Osmium — unexpected error", Native.MbOk | Native.MbIconError);
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { AppLog.Warn("background task: " + e.Exception.Message); e.SetObserved(); };

        Step("the tray host");
        using (host = new TrayHost(store, settings, cmd, pipe, new TrayParts(window, icon, platform), _ => launcher, AppPaths.HistoryFile, WatchRecords.DefaultFile,
            new EncoderChoice(EncoderChoice.DefaultMarkerPath)))
        {
            window.Attach(host);
            launcher.Attach(host);
            if (selfTestRun is not null)
            {
                host.SelfTestHandler = selfTestRun.Handle;
                window.Post(() => selfTestRun.Start(host, launcher));
            }
            Step("the menu's theme");
            DarkMenus.Apply();
            Step("the message loop");
            window.Post(host.Start);
            window.Run();
        }
        LogFile.Flush(TimeSpan.FromSeconds(2));
        running?.Dispose();
        single?.Dispose();
        return selfTestRun?.ExitCode ?? 0;
    }

    /// <summary>
    /// The single-instance mutex exists but its owner may have ended without releasing it (a crash): then this process
    /// takes it and runs, instead of forwarding to nobody. True when this process now owns it.
    /// </summary>
    internal static bool TakeAbandoned(Mutex single)
    {
        try { return single.WaitOne(0); }
        catch (AbandonedMutexException)
        {
            AppLog.Warn("The previous Osmium ended without releasing its single-instance lock; this one takes over.");
            return true;
        }
    }

    /// <summary>
    /// <c>--quit</c> with no tray process: a window process left after a tray crash reconnects every 2 s, so this
    /// process listens on the link for a few seconds, adopts it for the exit only, asks it to exit as <c>--quit</c> does
    /// (its unsaved edits are not kept, as today), waits up to 10 s and then ends it.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void QuitWindowAlone(string link)
    {
        if (Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ProgramFiles.Window)).Length == 0) return;
        var found = new TaskCompletionSource<LinkPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new PipeLinkListener(link, LinkMode.Normal);
        listener.Start(peer => found.TrySetResult(peer));
        if (!found.Task.Wait(TimeSpan.FromSeconds(5))) return;
        var peer = found.Task.Result;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (peer.Transport.ReceiveAsync(timeout.Token).GetAwaiter().GetResult() is Hello)
            {
                peer.Transport.SendAsync(new Welcome(true, LinkMode.Normal, null), timeout.Token).GetAwaiter().GetResult();
                peer.Transport.SendAsync(new ExitWindow { Id = 1 }, timeout.Token).GetAwaiter().GetResult();
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.Text.Json.JsonException or InvalidDataException) { }
        try
        {
            using var process = Process.GetProcessById(peer.ProcessId);
            if (!process.WaitForExit(TimeSpan.FromSeconds(10))) process.Kill();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        peer.Transport.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(1));
    }

    [SupportedOSPlatform("windows")]
    private static string UserKey()
    {
        try { return WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName; }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException) { return Environment.UserName; }
    }

    /// <summary>Logs the exception that ends the process: the log writes at once from here on, so this line and every
    /// line queued before it are in the file before the process ends.</summary>
    internal static void RecordFatal(object exception)
    {
        LogFile.Flush(TimeSpan.FromSeconds(2));
        AppLog.Error("fatal: " + exception);
    }
}
