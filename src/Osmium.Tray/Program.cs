using Osmium.Core.Serialization;
using Osmium.Desktop.Link;
using Osmium.Desktop.Shell;

[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(
    System.Runtime.InteropServices.DllImportSearchPath.ApplicationDirectory | System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace Osmium.Tray;

/// <summary>
/// <c>Osmium.App.exe</c>, the tray process: the same arguments and exit codes as the app it replaces. This first
/// version starts, shows nothing and ends; it ends at once on <c>--quit</c>. <c>--selftest-aot-parity &lt;file&gt;
/// [archives…]</c> writes the parity document (it reads and writes nothing of the user's).
/// </summary>
internal static class Program
{
    public const string AppUserModelId = "Osmium.Desktop";

    [STAThread]
    private static int Main(string[] args)
    {
        // First of all: restrict where native libraries load from (no other code has run yet).
        Osmium.Desktop.NativeLoading.Restrict();
        if (args.Length >= 2 && args[0] == "--selftest-aot-parity")
            return AotParity.RunAsync(args[1], (w, work) => CoreParity.WriteAsync(w, work, args[2..], CancellationToken.None)).GetAwaiter().GetResult();
        _ = AppCommand.Parse(args); // arguments are checked as today's; nothing runs yet
        return 0;
    }
}
