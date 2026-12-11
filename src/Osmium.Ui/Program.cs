using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Osmium.Core.Serialization;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(
    System.Runtime.InteropServices.DllImportSearchPath.ApplicationDirectory | System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace Osmium.Ui;

/// <summary>
/// <c>Osmium.Window.exe</c>, the window process, started by the tray process with <c>--link &lt;name&gt;</c>. Started
/// any other way it looks for the tray process for at most 2 s and otherwise starts <c>Osmium.App.exe</c> (which shows
/// Osmium) and exits. Other switches: <c>--smoke-alone [log]</c> (the shell on an offline host; writes the time to its
/// first frame to the log, <c>smoke-alone.log</c> by default, and exits) and <c>--selftest-aot-parity &lt;file&gt;
/// [archives…]</c> (the parity document). Neither opens the link or reads or writes a user file.
/// </summary>
internal static partial class Program
{
    public const string AppUserModelId = "Osmium.Desktop";

    /// <summary>How long a window process started by hand looks for the tray process.</summary>
    public static readonly TimeSpan FindTray = TimeSpan.FromSeconds(2);

    [STAThread]
    private static int Main(string[] args)
    {
        // First of all: restrict where native libraries load from (no other code has run yet).
        Desktop.NativeLoading.Restrict();
        var clock = Stopwatch.StartNew();
        if (args.Length >= 2 && args[0] == "--selftest-aot-parity")
            return AotParity.RunAsync(args[1], (w, work) => CoreParity.WriteAsync(w, work, args[2..], CancellationToken.None)).GetAwaiter().GetResult();
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Osmium's window runs on Windows.");
            return 1;
        }
        var parsed = WindowArgs.Parse(args);
        if (parsed.SmokeAlone)
        {
            string log = parsed.SmokeLog ?? "smoke-alone.log";
            App.Startup = desktop => SmokeAlone(desktop, clock, log);
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
        }
        return RunLinked(parsed, args);
    }

    [SupportedOSPlatform("windows")]
    private static int RunLinked(WindowArgs parsed, string[] args)
    {
        // A native crash ends the process at once (no error-reporting dialog keeps it and its pipe alive), so the tray's
        // crash rule applies.
        _ = WerSetFlags(WerFaultReportingNoUi);
        _ = SetErrorMode(GetErrorMode() | SemNoGpFaultErrorBox);
        try { _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId); } catch (EntryPointNotFoundException) { }
        // The installer's sentinel, held for the whole life of the process: it sees a window that outlives a tray crash.
        using var sentinel = new Mutex(false, "Osmium.App.Running");

        var mode = parsed.SelfTest ? LinkMode.SelfTest : LinkMode.Normal;
        string link = parsed.Link ?? LinkProtocol.PipeName(UserKey(), Process.GetCurrentProcess().SessionId);
        var timeout = parsed.Link is null ? FindTray : LinkProtocol.StartTimeout;
        var connection = LinkClient.ConnectAsync(link, mode, timeout).GetAwaiter().GetResult();
        switch (connection.Outcome)
        {
            case LinkOutcome.Connected:
                break;
            case LinkOutcome.Refused:
                AppLog.Error("Osmium's window was refused by the tray process: " + connection.Reason);
                if (connection.UserText is { } text) MessageBoxW(0, text, "Osmium", 0x10 /* MB_ICONERROR */);
                return 1;
            default:
                // No tray process answers (started by hand), or another window is linked: Osmium.App.exe shows Osmium
                // (it forwards "show" to a running tray process or becomes it).
                AppLog.Info($"Osmium's window starts Osmium ({connection.Reason}).");
                ProgramStarter.Start(ProgramFiles.Tray)?.Handle.Dispose();
                return 0;
        }

        // A self-test run's window keeps to the run's folder, as its tray process does (honoured only after a self-test
        // handshake).
        if (connection.Mode == LinkMode.SelfTest && parsed.SelfTest && parsed.SelfTestOut is { } runOut)
            AppPaths.Override = Path.Combine(Path.GetFullPath(runOut), "data");
        ModuleCheck.CheckThisProcess(trayProcess: false); // its lines reach the tray's log once the window runs
        var host = HostLink.ConnectBeforeUi(connection.Transport!, connection.Mode);
        host.Encoders = new WindowEncoders(new EncoderChoice(WindowEncoders.DefaultMarkerPath));
        MainWindow.StartOsmium = () => ProgramStarter.Start(ProgramFiles.Tray, "--tray")?.Handle.Dispose();
        App.Startup = desktop =>
        {
            if (App.Instance is { } app) app.Host = host;
            host.UiReady(); // the dispatcher exists now, on this thread: the tray's first messages are handled
            var life = new WindowHost(host, () => LinkClient.ConnectAsync(link, mode, FindTray), code => desktop.Shutdown(code));
            life.Attach(desktop);
            life.Start();
            AppLog.Info("Osmium's window is linked.");
            // Self-test switches count only when the tray's handshake said self-test.
            if (connection.Mode == LinkMode.SelfTest && parsed.SelfTest && parsed.SelfTestOut is { } outDir)
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (parsed.SelfTestProbe is { } page) SelfTest.SelfTest.ShowForProbe(host, outDir, page);
                    else SelfTest.SelfTest.RunLinked(host, life, outDir, parsed.SelfTestDark);
                }, Avalonia.Threading.DispatcherPriority.Background);
        };
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Avalonia on the Win32 platform with Skia drawing and HarfBuzz shaping; no other platform is probed.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseWin32().UseSkia().UseHarfBuzz()
            // The GPU first; then OpenGL; then software drawing (remote sessions, virtual machines and PCs without a
            // working GPU driver), so the window never stays black.
            .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Wgl, Win32RenderingMode.Software] });

    /// <summary>Shows the main window on an offline host, logs the time from the process's start to its first frame,
    /// and exits with 0 (1 when no frame came within 30 s).</summary>
    private static void SmokeAlone(IClassicDesktopStyleApplicationLifetime desktop, Stopwatch clock, string log)
    {
        var window = new MainWindow(HostLink.Offline());
        var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        timeout.Token.Register(() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            File.WriteAllText(log, "FAIL  no first frame within 30 s\n");
            desktop.Shutdown(1);
        }));
        window.Opened += (_, _) => window.RequestAnimationFrame(_ =>
        {
            timeout.Dispose();
            File.WriteAllText(log, string.Create(CultureInfo.InvariantCulture,
                $"ok    first frame {clock.ElapsedMilliseconds} ms after start; pages: {string.Join(", ", PageNames.All)}\n"));
            window.Close();
            desktop.Shutdown(0);
        });
        window.Show();
    }

    [SupportedOSPlatform("windows")]
    private static string UserKey()
    {
        try { return WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName; }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException) { return Environment.UserName; }
    }

    private const uint WerFaultReportingNoUi = 0x20, SemNoGpFaultErrorBox = 0x2;

    [LibraryImport("kernel32.dll")]
    private static partial int WerSetFlags(uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetErrorMode(uint mode);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetErrorMode();

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint owner, string text, string caption, uint type);
}
