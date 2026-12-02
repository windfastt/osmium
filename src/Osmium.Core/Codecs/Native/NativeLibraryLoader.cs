using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

[assembly: InternalsVisibleTo("Osmium.Native.LoadProbe")]

namespace Osmium.Core.Codecs.Native;

/// <summary>Why the native encoders are or are not in use.</summary>
public enum NativeStatus
{
    /// <summary>The library is loaded and every check passed.</summary>
    Active,
    /// <summary>Not looked for: the built-in encoders were chosen, or this is a single-file build.</summary>
    Disabled,
    /// <summary>No library beside the program, or this build of Osmium knows no library hash for this architecture.</summary>
    NotFound,
    /// <summary>The file is there but could not be read or loaded (for example blocked by security software).</summary>
    LoadFailed,
    /// <summary>The file is not the one this build of Osmium expects (hash, file identity, exports, interface number,
    /// generation or versions differ). It is never used.</summary>
    Mismatch,
}

/// <summary>Everything the loader decides on; <see cref="NativeLibraryLoader.Defaults"/> gives the real values, tests
/// pass others.</summary>
internal sealed record LoaderOptions
{
    public required string BaseDirectory { get; init; }
    public required Architecture Architecture { get; init; }
    public required bool Windows { get; init; }
    public required bool SingleFile { get; init; }
    /// <summary>Lower-case hex SHA-256 the file must have; null when this build was made without the library.</summary>
    public required string? ExpectedSha256 { get; init; }
    public required int ExpectedAbi { get; init; }
    public required string ExpectedGeneration { get; init; }
    public required string ExpectedVersions { get; init; }
    /// <summary>Tests only: called with the path while the file is held, after the hash matched and before it is
    /// loaded (to check that nobody can replace or delete it then).</summary>
    public Action<string>? WhileHeld { get; init; }
}

internal readonly record struct LoadResult(NativeStatus Status, string Message, NativeApi? Api, string? Path);

/// <summary>
/// Loads osmium_native from exactly one path, the program's own folder plus the file name for the process
/// architecture, and only after the file's SHA-256 matched the value compiled into Osmium.Core: no code of any other
/// file ever runs. The file is held open with writes and deletes denied from the hash until after the load, and the
/// loaded module's file identity is compared with it afterwards. Single-file builds load nothing.
/// </summary>
internal static class NativeLibraryLoader
{
    /// <summary>Largest file accepted for hashing; the library is about 1 MB.</summary>
    internal const long MaxLibrarySize = 64L << 20;

    public static string FileName(Architecture arch, bool windows)
    {
        string a = arch switch { Architecture.X64 => "x64", Architecture.Arm64 => "arm64", _ => arch.ToString().ToLowerInvariant() };
        return windows ? $"osmium_native-{a}.dll" : $"libosmium_native-{a}.so";
    }

    /// <summary>True when this process runs from a single-file bundle (or from its extraction folder).</summary>
    public static bool IsSingleFile()
    {
        // An empty Location is exactly how a bundled assembly is recognised (the single-file analyzer's IL3000
        // warns about relying on it as a path, which this does not).
#pragma warning disable IL3000
        if (string.IsNullOrEmpty(typeof(NativeLibraryLoader).Assembly.Location)) return true;
#pragma warning restore IL3000
        // A bundle that extracts its assemblies runs them from a temporary folder: the program itself is elsewhere.
        // (A program started through the dotnet host, as tests and "dotnet x.dll" are, is never a bundle.)
        string? process = Environment.ProcessPath;
        if (string.IsNullOrEmpty(process)) return false;
        string name = Path.GetFileNameWithoutExtension(process);
        if (name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return false;
        string? dir = Path.GetDirectoryName(process);
        if (dir == null) return false;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)), cmp);
    }

    public static LoaderOptions Defaults()
    {
        var arch = RuntimeInformation.ProcessArchitecture;
        bool windows = OperatingSystem.IsWindows();
        return new LoaderOptions
        {
            BaseDirectory = AppContext.BaseDirectory,
            Architecture = arch,
            Windows = windows,
            SingleFile = IsSingleFile(),
            ExpectedSha256 = NativeExpected.Sha256For(windows ? (arch == Architecture.Arm64 ? "win-arm64" : "win-x64") :
                arch == Architecture.X64 ? "linux-x64" : "none"),
            ExpectedAbi = NativeExpected.Abi,
            ExpectedGeneration = NativeExpected.Generation,
            ExpectedVersions = NativeExpected.Versions,
        };
    }

    public static LoadResult TryLoad(LoaderOptions o)
    {
        if (o.SingleFile)
            return new(NativeStatus.Disabled, "single-file build: the native library is never loaded", null, null);
        if (o.Architecture is not (Architecture.X64 or Architecture.Arm64) || (!o.Windows && o.Architecture != Architecture.X64))
            return new(NativeStatus.NotFound, $"no native library is built for {RuntimeInformation.OSDescription} {o.Architecture}", null, null);
        if (o.ExpectedSha256 == null)
            return new(NativeStatus.NotFound, "this build of Osmium was made without the native library", null, null);

        string path = Path.Combine(Path.GetFullPath(o.BaseDirectory), FileName(o.Architecture, o.Windows));
        FileStream held;
        try
        {
            // FileShare.Read only: nobody can write, replace or delete the file while it is hashed and loaded.
            held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
        }
        catch (FileNotFoundException) { return new(NativeStatus.NotFound, $"{Path.GetFileName(path)} is not in the program folder", null, path); }
        catch (DirectoryNotFoundException) { return new(NativeStatus.NotFound, "the program folder does not exist", null, path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(NativeStatus.LoadFailed, $"{Path.GetFileName(path)} could not be opened: {e.Message}", null, path);
        }
        using (held)
        {
            string actual;
            try
            {
                long length = held.Length;
                if (length > MaxLibrarySize)
                    return new(NativeStatus.Mismatch, $"{Path.GetFileName(path)} is {length} bytes, larger than any native library", null, path);
                actual = Convert.ToHexStringLower(SHA256.HashData(held));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new(NativeStatus.LoadFailed, $"{Path.GetFileName(path)} could not be read: {e.Message}", null, path);
            }
            if (!string.Equals(actual, o.ExpectedSha256, StringComparison.Ordinal))
                return new(NativeStatus.Mismatch,
                    $"{Path.GetFileName(path)} has SHA-256 {actual}; this build of Osmium expects {o.ExpectedSha256}", null, path);
            o.WhileHeld?.Invoke(path);

            nint handle;
            if (o.Windows)
            {
                handle = Kernel32.LoadLibraryEx(path, 0, Kernel32.LoadLibrarySearchSystem32);
                if (handle == 0)
                    return new(NativeStatus.LoadFailed, $"Windows could not load {Path.GetFileName(path)} (error {Marshal.GetLastPInvokeError()})", null, path);
                string? identity = CheckIdentity(handle, held.SafeFileHandle);
                if (identity != null) return new(NativeStatus.Mismatch, identity, null, path);
            }
            else if (!NativeLibrary.TryLoad(path, out handle))
                return new(NativeStatus.LoadFailed, $"{Path.GetFileName(path)} could not be loaded", null, path);

            var api = NativeApi.Resolve(handle, path);
            if (api == null) return new(NativeStatus.Mismatch, $"{Path.GetFileName(path)} lacks an export of the native interface", null, path);
            return CheckIdentityStrings(api, o, path);
        }
    }

    private static unsafe LoadResult CheckIdentityStrings(NativeApi api, LoaderOptions o, string path)
    {
        int abi = api.Abi();
        if (abi != o.ExpectedAbi)
            return new(NativeStatus.Mismatch, $"the native library has interface number {abi}; this build of Osmium expects {o.ExpectedAbi}", null, path);
        string generation = NativeApi.ReadConstant(api.Generation());
        if (generation != o.ExpectedGeneration)
            return new(NativeStatus.Mismatch, $"the native library is encoder generation '{generation}'; this build of Osmium expects '{o.ExpectedGeneration}'", null, path);
        string versions = NativeApi.ReadConstant(api.Versions());
        if (versions != o.ExpectedVersions)
            return new(NativeStatus.Mismatch, $"the native library contains '{versions}'; this build of Osmium expects '{o.ExpectedVersions}'", null, path);
        return new(NativeStatus.Active, $"{generation} ({versions})", api, path);
    }

    /// <summary>Windows: the loaded module's file must be the very file that was hashed (same volume and file id).
    /// Returns null when it is, otherwise the reason.</summary>
    private static string? CheckIdentity(nint module, SafeFileHandle held)
    {
        string? loadedPath = ModulePath(module);
        if (loadedPath == null) return "the loaded module's path could not be read";
        SafeFileHandle loaded;
        try { loaded = File.OpenHandle(loadedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"the loaded module's file could not be opened: {e.Message}";
        }
        using (loaded)
        {
            var a = FileIdentity(held);
            var b = FileIdentity(loaded);
            if (a == null || b == null) return "the file identity of the native library could not be read";
            return a == b ? null : "the loaded module is not the file that was checked";
        }
    }

    /// <summary>GetModuleFileNameW with a buffer that grows until the whole path fits (long paths included).</summary>
    internal static unsafe string? ModulePath(nint module)
    {
        for (uint size = 512; size <= 65536; size *= 2)
        {
            var buffer = new char[size];
            uint n;
            fixed (char* p = buffer) n = Kernel32.GetModuleFileName(module, p, size);
            if (n == 0) return null;
            if (n < size && Marshal.GetLastPInvokeError() != Kernel32.ErrorInsufficientBuffer) return new string(buffer, 0, (int)n);
        }
        return null;
    }

    private static unsafe string? FileIdentity(SafeFileHandle h)
    {
        Kernel32.FileIdInfo info;
        if (Kernel32.GetFileInformationByHandleEx(h, Kernel32.FileIdInfoClass, &info, (uint)sizeof(Kernel32.FileIdInfo)))
            return $"{info.VolumeSerialNumber:x16}:{Convert.ToHexString(new ReadOnlySpan<byte>(info.FileId, 16))}";
        if (Kernel32.GetFileInformationByHandle(h, out var old))
            return $"{old.VolumeSerialNumber:x8}:{old.FileIndexHigh:x8}{old.FileIndexLow:x8}";
        return null;
    }
}
