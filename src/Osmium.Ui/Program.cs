using Avalonia;
using Osmium.Core.Serialization;
using Osmium.Desktop.Link;

[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(
    System.Runtime.InteropServices.DllImportSearchPath.ApplicationDirectory | System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace Osmium.Ui;

/// <summary>
/// <c>Osmium.Window.exe</c>, the window process, started by the tray process with <c>--link &lt;name&gt;</c>. Other
/// switches: <c>--smoke-alone</c> (the shell on an offline host with sample data; exits after its first frame) and
/// <c>--selftest-aot-parity &lt;file&gt; [archives…]</c> (the parity document). Neither opens the link or reads or
/// writes a user file.
/// </summary>
internal static class Program
{
    public const string AppUserModelId = "Osmium.Desktop";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--selftest-aot-parity")
            return AotParity.RunAsync(args[1], (w, work) => CoreParity.WriteAsync(w, work, args[2..], CancellationToken.None)).GetAwaiter().GetResult();
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Osmium's window runs on Windows.");
            return 1;
        }
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Avalonia on the Win32 platform with Skia drawing and HarfBuzz shaping; no other platform is probed.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseWin32().UseSkia().UseHarfBuzz();
}
