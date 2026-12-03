using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Osmium.Desktop.Link;

namespace Osmium.Tray.Host.Tray;

/// <summary>
/// The native menu follows the system's app theme, light or dark, and a switch while running. Windows offers this only
/// through three uxtheme exports it names by ordinal alone and does not document (135 <c>SetPreferredAppMode</c>, 136
/// <c>FlushMenuThemes</c>, 104 <c>RefreshImmersiveColorPolicyState</c>). The ordinals are not a stable contract, so the
/// calls are made only on the Windows builds listed as seen working, with uxtheme loaded from System32 only and the
/// exports called through unmanaged function pointers; on any other build, a missing export or a failed call the menu
/// stays Windows' light menu, logged once. High contrast is Windows' own system colours either way.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class DarkMenus
{
    /// <summary>The owner's choice for the tray menu's dark mode: the ordinals on the listed builds.</summary>
    public static bool Enabled { get; } = true;

    /// <summary>Windows builds on which the three ordinals were seen to do this: 26100 (Windows 11 24H2, x64) and 26200
    /// (Windows 11 25H2, ARM64) on CI.</summary>
    public static IReadOnlySet<int> Builds { get; } = new HashSet<int> { 26100, 26200 };

    private const int AllowDark = 1; // follows the system's app theme
    private const uint LoadLibrarySearchSystem32 = 0x800;

    private static bool _resolved, _loggedOff;
    private static delegate* unmanaged[Stdcall]<int, int> _setPreferredAppMode;
    private static delegate* unmanaged[Stdcall]<void> _flushMenuThemes, _refreshPolicy;

    /// <summary>Sets the mode and refreshes the menus' theme (at start and on every theme change). True when applied.</summary>
    public static bool Apply()
    {
        if (!Enabled) return false;
        if (!Resolve()) return false;
        int before = _setPreferredAppMode(AllowDark);
        _refreshPolicy();
        _flushMenuThemes();
        AppLog.Info($"Tray menu follows the app theme (preferred mode set; previous {before}).");
        return true;
    }

    private static bool Resolve()
    {
        if (_resolved) return _setPreferredAppMode != null;
        _resolved = true;
        int build = Environment.OSVersion.Version.Build;
        if (!Builds.Contains(build)) return Off($"Windows build {build} is not one the dark menu was seen working on");
        nint uxtheme = LoadLibraryExW("uxtheme.dll", 0, LoadLibrarySearchSystem32);
        if (uxtheme == 0) return Off("uxtheme.dll could not be loaded from System32");
        nint set = GetProcAddress(uxtheme, 135), flush = GetProcAddress(uxtheme, 136), refresh = GetProcAddress(uxtheme, 104);
        if (set == 0 || flush == 0 || refresh == 0) return Off("an export is missing");
        _setPreferredAppMode = (delegate* unmanaged[Stdcall]<int, int>)set;
        _flushMenuThemes = (delegate* unmanaged[Stdcall]<void>)flush;
        _refreshPolicy = (delegate* unmanaged[Stdcall]<void>)refresh;
        return true;
    }

    private static bool Off(string why)
    {
        if (!_loggedOff) { _loggedOff = true; AppLog.Info("The tray menu stays light: " + why + "."); }
        return false;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint LoadLibraryExW(string name, nint file, uint flags);

    /// <summary><c>GetProcAddress</c> by ordinal (the name pointer's low word).</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetProcAddress(nint module, nint ordinal);
}
