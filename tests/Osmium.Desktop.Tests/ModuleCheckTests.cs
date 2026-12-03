using Osmium.Desktop.Link;

namespace Osmium.Desktop.Tests;

/// <summary>Shipped native libraries load only from the exact program folder.</summary>
public class ModuleCheckTests
{
    private static string P(params string[] parts) => Path.GetFullPath(Path.Combine(parts));

    [Fact]
    public void AShippedLibraryFromElsewhereIsAnErrorAndForeignModulesAreNotes()
    {
        string root = P(Path.GetTempPath(), "mc");
        string program = P(root, "Osmium"), twin = P(root, "Osmium-evil"), windows = P(root, "Windows");
        string[] shipped = ["libSkiaSharp.dll", "osmium_native-x64.dll"];
        var loaded = new[]
        {
            P(program, "libSkiaSharp.dll"),                // fine
            P(twin, "osmium_native-x64.dll"),              // the prefix twin: error
            P(windows, "System32", "kernel32.dll"),        // Windows: nothing
            P(root, "Antivirus", "hook64.dll"),            // a note
            P(program, "Osmium.App.exe"),                  // the program folder's own: nothing
        };
        var findings = ModuleCheck.Classify(loaded, program, shipped, windows, []);
        Assert.Equal([(true, P(twin, "osmium_native-x64.dll")), (false, P(root, "Antivirus", "hook64.dll"))],
            findings.Select(f => (f.Error, f.Path)));
    }

    [Fact]
    public void TheTrayProcessMustNotLoadTheWindowsRenderingLibraries()
    {
        string program = P(Path.GetTempPath(), "mc", "Osmium"), windows = P(Path.GetTempPath(), "mc", "Windows");
        var findings = ModuleCheck.Classify([P(program, "libSkiaSharp.dll"), P(program, "osmium_native-x64.dll")], program,
            ["libSkiaSharp.dll", "osmium_native-x64.dll"], windows, ModuleCheck.WindowOnly);
        var error = Assert.Single(findings);
        Assert.True(error.Error);
        Assert.EndsWith("libSkiaSharp.dll", error.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void AWindowsLibrarysNameFromOutsideWindowsIsAnError()
    {
        string root = P(Path.GetTempPath(), "mc");
        string program = P(root, "Osmium"), windows = P(root, "Windows"), downloads = P(root, "Downloads");
        var findings = ModuleCheck.Classify([P(downloads, "version.dll"), P(windows, "System32", "version.dll"), P(program, "version.dll")],
            program, [], windows, [], name => name == "version.dll");
        Assert.Equal([P(downloads, "version.dll"), P(program, "version.dll")], findings.Where(f => f.Error).Select(f => f.Path));
    }
}
