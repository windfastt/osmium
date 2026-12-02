using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Osmium.Core.Codecs.Native;

namespace Osmium.Core.Tests.Native;

internal static class NativeTestSupport
{
    /// <summary>Skips (with the reason) unless the native encoders are active. With OSMIUM_ENCODERS=native, as in CI,
    /// a missing library fails instead, so it can never pass as a skip.</summary>
    public static void RequireNative()
    {
        if (NativeEncoders.Status == NativeStatus.Active) return;
        if (NativeEncoders.Mode == EncoderMode.Native)
            Assert.Fail("OSMIUM_ENCODERS=native, but the native encoders cannot be used: " + NativeEncoders.StatusMessage);
        Assert.Skip($"The native encoders are not active ({NativeEncoders.StatusMessage}); CI runs this with OSMIUM_ENCODERS=native.");
    }

    public static string RepoRoot([CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", ".."));

    public static string Rid => OperatingSystem.IsWindows()
        ? (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64")
        : "linux-x64";

    public static string LibraryFileName => NativeLibraryLoader.FileName(RuntimeInformation.ProcessArchitecture, OperatingSystem.IsWindows());

    /// <summary>The test-only marker library built by native/build.sh --tests (or build.ps1 -Tests), or null.</summary>
    public static string? MarkerLibrary()
    {
        string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        string name = OperatingSystem.IsWindows() ? $"osmium_native_marker-{arch}.dll" : $"libosmium_native_marker-{arch}.so";
        string path = Path.Combine(RepoRoot(), "artifacts", "native-test", Rid, name);
        return File.Exists(path) ? path : null;
    }

    /// <summary>A new empty folder under the system temporary folder, deleted by <see cref="IDisposable.Dispose"/>.</summary>
    public sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "osmium-native-test-" + Guid.NewGuid().ToString("N"));
        public TempFolder() => Directory.CreateDirectory(Path);
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
