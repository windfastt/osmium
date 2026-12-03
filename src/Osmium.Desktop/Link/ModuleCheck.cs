using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Osmium.Desktop.Link;

/// <summary>One finding of <see cref="ModuleCheck"/>: an error (a shipped library loaded from elsewhere, or a library the
/// tray process must not load) or a note (a module from outside Windows' folder the system put there).</summary>
public sealed record ModuleFinding(bool Error, string Path, string Reason)
{
    public override string ToString() => $"{(Error ? "error" : "note")}: {Path} ({Reason})";
}

/// <summary>
/// Native libraries load from the exact install folder only. Each loaded module is compared by whole normalised path
/// (never a prefix: <c>C:\Osmium</c> must not match <c>C:\Osmium-evil</c>): a module whose file name is one the app ships
/// must be the program folder's file; a module with the name of a System32 library must come from Windows' folder; the
/// tray process must load none of the window's rendering libraries; any other
/// module outside Windows' folder (input methods, antivirus or shell extensions) is noted once, never an error.
/// </summary>
public static partial class ModuleCheck
{
    /// <summary>The window's rendering libraries, which the tray process never loads.</summary>
    public static IReadOnlyList<string> WindowOnly { get; } = ["libSkiaSharp.dll", "libHarfBuzzSharp.dll", "av_libglesv2.dll"];

    /// <summary>The findings for <paramref name="loaded"/> module paths (final paths), given the program folder, the
    /// file names shipped in it, Windows' folder, and the names this process must not load.</summary>
    public static IReadOnlyList<ModuleFinding> Classify(IEnumerable<string> loaded, string programFolder, IEnumerable<string> shipped,
        string windowsFolder, IEnumerable<string> forbidden, Func<string, bool>? isSystemName = null)
    {
        var shippedNames = new HashSet<string>(shipped, StringComparer.OrdinalIgnoreCase);
        var forbiddenNames = new HashSet<string>(forbidden, StringComparer.OrdinalIgnoreCase);
        string windows = Path.TrimEndingDirectorySeparator(Path.GetFullPath(windowsFolder)) + Path.DirectorySeparatorChar;
        var findings = new List<ModuleFinding>();
        foreach (var raw in loaded.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.GetFullPath(ProgramFiles.StripPrefix(raw));
            string name = Path.GetFileName(path);
            if (forbiddenNames.Contains(name))
                findings.Add(new ModuleFinding(true, path, "this process must not load it"));
            else if (shippedNames.Contains(name))
            {
                if (!ProgramFiles.IsWholePath(path, programFolder, name))
                    findings.Add(new ModuleFinding(true, path, "a library Osmium ships, loaded from outside the program folder"));
            }
            else if (isSystemName?.Invoke(name) == true && !path.StartsWith(windows, StringComparison.OrdinalIgnoreCase))
                findings.Add(new ModuleFinding(true, path, "a Windows library's name, loaded from outside Windows' folder"));
            else if (!path.StartsWith(windows, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(Path.GetFullPath(programFolder)), StringComparison.OrdinalIgnoreCase))
                findings.Add(new ModuleFinding(false, path, "loaded by the system from outside Windows' folder"));
        }
        return findings;
    }

    /// <summary>Checks this process's modules and logs each finding (errors as errors); the findings.</summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<ModuleFinding> CheckThisProcess(bool trayProcess)
    {
        var shipped = Directory.Exists(ProgramFiles.Folder)
            ? Directory.EnumerateFiles(ProgramFiles.Folder, "*.dll").Select(Path.GetFileName).OfType<string>().ToList()
            : [];
        var findings = Classify(LoadedModules(), ProgramFiles.Folder, shipped, Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            trayProcess ? WindowOnly : [], name => File.Exists(Path.Combine(Environment.SystemDirectory, name)));
        foreach (var f in findings)
            if (f.Error) AppLog.Error("Module check: " + f);
            else AppLog.Info("Module check: " + f);
        AppLog.Info($"Module check: {findings.Count(f => f.Error)} error(s), {findings.Count(f => !f.Error)} note(s).");
        return findings;
    }

    /// <summary>The final paths of the modules loaded in this process.</summary>
    [SupportedOSPlatform("windows")]
    public static unsafe IReadOnlyList<string> LoadedModules()
    {
        nint process = GetCurrentProcess();
        var modules = new nint[512];
        uint needed;
        while (true)
        {
            fixed (nint* m = modules)
                if (!K32EnumProcessModulesEx(process, m, (uint)(modules.Length * sizeof(nint)), out needed, ListModulesAll)) return [];
            if (needed <= modules.Length * sizeof(nint)) break;
            if (needed > 1 << 20) return [];
            modules = new nint[needed / sizeof(nint) + 16];
        }
        var paths = new List<string>();
        for (int i = 0; i < needed / sizeof(nint); i++)
        {
            uint size = 512;
            while (true)
            {
                var buffer = new char[size];
                uint n;
                fixed (char* b = buffer) n = K32GetModuleFileNameExW(process, modules[i], b, size);
                if (n == 0) break;
                if (n < size - 1) { paths.Add(ProgramFiles.FinalPathOf(new string(buffer, 0, (int)n)) ?? new string(buffer, 0, (int)n)); break; }
                if (size >= 32_768) break;
                size *= 2; // the buffer was too small: grow it
            }
        }
        return paths;
    }

    private const uint ListModulesAll = 0x03;

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool K32EnumProcessModulesEx(nint process, nint* modules, uint size, out uint needed, uint filter);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial uint K32GetModuleFileNameExW(nint process, nint module, char* name, uint size);
}
