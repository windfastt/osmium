using System.Runtime.InteropServices;

namespace Osmium.Desktop;

/// <summary>
/// Where the executables load native libraries from. Called first thing in <c>Main</c> of both executables, before any
/// other code can load a library: Windows then searches only the program folder and System32, and the libraries that are
/// delay-loaded (bcrypt.dll: neither a KnownDLL nor an API set, so not a static import) are loaded from System32 by
/// full path, so a file planted beside a portable copy is never used in their place.
/// </summary>
public static partial class NativeLoading
{
    private const uint SearchApplicationDir = 0x200, SearchSystem32 = 0x800;

    /// <summary>System libraries the executables delay-load (the link step names each with /DELAYLOAD).</summary>
    public static IReadOnlyList<string> DelayLoaded { get; } = ["bcrypt.dll"];

    /// <summary>Restricts the search order and loads <see cref="DelayLoaded"/> from System32. Does nothing outside
    /// Windows. Returns false when a call failed (the caller logs it once; startup goes on).</summary>
    public static bool Restrict()
    {
        if (!OperatingSystem.IsWindows()) return true;
        bool ok = SetDefaultDllDirectories(SearchApplicationDir | SearchSystem32);
        foreach (var name in DelayLoaded)
            ok &= LoadLibraryExW(name, 0, SearchSystem32) != 0;
        return ok;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint flags);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint LoadLibraryExW(string name, nint file, uint flags);
}
