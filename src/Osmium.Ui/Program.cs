using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Osmium.Core.Serialization;
using Osmium.Desktop.Link;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(
    System.Runtime.InteropServices.DllImportSearchPath.ApplicationDirectory | System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace Osmium.Ui;

/// <summary>
/// <c>Osmium.Window.exe</c>, the window process, started by the tray process with <c>--link &lt;name&gt;</c>. Other
/// switches: <c>--smoke-alone [log]</c> (the shell on an offline host; writes the time to its first frame to the log,
/// <c>smoke-alone.log</c> by default, and exits) and <c>--selftest-aot-parity &lt;file&gt; [archives…]</c> (the parity
/// document). Neither opens the link or reads or writes a user file.
/// </summary>
internal static class Program
{
    public const string AppUserModelId = "Osmium.Desktop";

    [STAThread]
    private static int Main(string[] args)
    {
        // First of all: restrict where native libraries load from (no other code has run yet).
        Osmium.Desktop.NativeLoading.Restrict();
        var clock = Stopwatch.StartNew();
        if (args.Length >= 2 && args[0] == "--selftest-aot-parity")
            return AotParity.RunAsync(args[1], (w, work) => CoreParity.WriteAsync(w, work, args[2..], CancellationToken.None)).GetAwaiter().GetResult();
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Osmium's window runs on Windows.");
            return 1;
        }
        if (args.Length >= 1 && args[0] == "--smoke-alone")
        {
            string log = args.Length >= 2 ? args[1] : "smoke-alone.log";
            App.Startup = desktop => SmokeAlone(desktop, clock, log);
        }
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Avalonia on the Win32 platform with Skia drawing and HarfBuzz shaping; no other platform is probed.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseWin32().UseSkia().UseHarfBuzz();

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
}
