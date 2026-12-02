using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Osmium.Core.Codecs.Native;

namespace Osmium.Core.Tests.Native;

/// <summary>
/// The loader's decisions, in this process, for every case that loads no other copy of the library: a refused file
/// is never passed to the system loader, so nothing here can leave a library loaded from a temporary folder. Cases
/// that load a library from another folder run in a child process.
/// </summary>
[Collection("Native encoders")]
public sealed class NativeLoaderTests
{
    private static LoaderOptions Options(string folder, string? sha) => NativeLibraryLoader.Defaults() with
    {
        BaseDirectory = folder,
        SingleFile = false,
        ExpectedSha256 = sha,
    };

    private static string RealLibrary => Path.Combine(AppContext.BaseDirectory, NativeTestSupport.LibraryFileName);

    private static string RealSha256()
    {
        if (!File.Exists(RealLibrary)) Assert.Skip($"{RealLibrary} is not built (native/build.sh)");
        return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(RealLibrary)));
    }

    [Fact]
    public void AnEmptyProgramFolderIsNotFound()
    {
        using var t = new NativeTestSupport.TempFolder();
        var r = NativeLibraryLoader.TryLoad(Options(t.Path, new string('0', 64)));
        Assert.Equal(NativeStatus.NotFound, r.Status);
        Assert.Null(r.Api);
    }

    [Fact]
    public void AFileWithAnotherHashIsAMismatchAndIsNeverLoaded()
    {
        using var t = new NativeTestSupport.TempFolder();
        File.WriteAllBytes(Path.Combine(t.Path, NativeTestSupport.LibraryFileName), [0x4D, 0x5A, 1, 2, 3]);
        var r = NativeLibraryLoader.TryLoad(Options(t.Path, RealSha256()));
        Assert.Equal(NativeStatus.Mismatch, r.Status);
        Assert.Contains("SHA-256", r.Message);
        Assert.Null(r.Api);
        // Not loaded: on Windows a loaded file could not be deleted.
        File.Delete(Path.Combine(t.Path, NativeTestSupport.LibraryFileName));
    }

    [Fact]
    public void APlantedLibraryWithTheRightExportsNeverRuns()
    {
        string? marker = NativeTestSupport.MarkerLibrary();
        if (marker == null) Assert.Skip("the marker library is not built (native/build.sh --tests)");
        using var t = new NativeTestSupport.TempFolder();
        string planted = Path.Combine(t.Path, NativeTestSupport.LibraryFileName);
        File.Copy(marker, planted);
        string markerFile = Path.Combine(t.Path, "marker.txt");
        Environment.SetEnvironmentVariable("OSMIUM_MARKER_FILE", markerFile);
        try
        {
            var mismatch = NativeLibraryLoader.TryLoad(Options(t.Path, RealSha256()));
            Assert.Equal(NativeStatus.Mismatch, mismatch.Status);
            var single = NativeLibraryLoader.TryLoad(Options(t.Path, RealSha256()) with { SingleFile = true });
            Assert.Equal(NativeStatus.Disabled, single.Status);
            Assert.Contains("single-file", single.Message);
            Assert.False(File.Exists(markerFile), "code of the planted library ran");
            File.Delete(planted);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OSMIUM_MARKER_FILE", null);
        }
    }

    [Fact]
    public void ABuildWithoutACompiledHashLoadsNothing()
    {
        var r = NativeLibraryLoader.TryLoad(Options(AppContext.BaseDirectory, null));
        Assert.Equal(NativeStatus.NotFound, r.Status);
        Assert.Contains("without the native library", r.Message);
        Assert.Null(r.Api);
    }

    [Fact]
    public void ASingleFileBuildLooksForNothing()
    {
        var r = NativeLibraryLoader.TryLoad(Options(AppContext.BaseDirectory, RealSha256()) with { SingleFile = true });
        Assert.Equal(NativeStatus.Disabled, r.Status);
        Assert.Null(r.Path);
    }

    [Fact]
    public void ThisTestProcessIsNotASingleFileBuild() => Assert.False(NativeLibraryLoader.IsSingleFile());

    [Theory]
    [InlineData("abi")]
    [InlineData("generation")]
    [InlineData("versions")]
    public void ALibraryReportingAnotherIdentityIsAMismatch(string what)
    {
        NativeTestSupport.RequireNative();
        var o = Options(AppContext.BaseDirectory, RealSha256());
        o = what switch
        {
            "abi" => o with { ExpectedAbi = o.ExpectedAbi + 1 },
            "generation" => o with { ExpectedGeneration = "native-0" },
            _ => o with { ExpectedVersions = "lzma-sdk 26.05; zstd 1.5.7" },
        };
        var r = NativeLibraryLoader.TryLoad(o);
        Assert.Equal(NativeStatus.Mismatch, r.Status);
        Assert.Null(r.Api);
        Assert.Contains(what == "abi" ? "interface number" : what == "generation" ? "native-0" : "26.05", r.Message);
    }

    [Fact]
    public void TheRealLibraryLoadsFromTheProgramFolder()
    {
        NativeTestSupport.RequireNative();
        var r = NativeLibraryLoader.TryLoad(NativeLibraryLoader.Defaults());
        Assert.Equal(NativeStatus.Active, r.Status);
        Assert.Equal(Path.GetFullPath(RealLibrary), r.Path);
        Assert.Equal(EncoderGeneration.Native1, EncoderGeneration.Active);
        Assert.StartsWith("native (LZMA SDK 26.06, Zstandard 1.5.7)", NativeEncoders.Describe());
    }

    [Fact]
    public void TheFileNameCarriesTheArchitecture()
    {
        Assert.Equal("osmium_native-x64.dll", NativeLibraryLoader.FileName(Architecture.X64, windows: true));
        Assert.Equal("osmium_native-arm64.dll", NativeLibraryLoader.FileName(Architecture.Arm64, windows: true));
        Assert.Equal("libosmium_native-x64.so", NativeLibraryLoader.FileName(Architecture.X64, windows: false));
    }

    [Fact]
    public void ConfigureAfterTheDecisionThrows()
    {
        _ = NativeEncoders.ActiveGeneration;   // decides, if nothing did yet
        Assert.True(NativeEncoders.IsDecided);
        var e = Assert.Throws<InvalidOperationException>(() => NativeEncoders.Configure(EncoderMode.Managed));
        Assert.Contains("next start", e.Message);
    }

    [Fact]
    public void TheModeNamesParse()
    {
        Assert.True(NativeEncoders.TryParse("auto", out var a) && a == EncoderMode.Auto);
        Assert.True(NativeEncoders.TryParse(" Native ", out var n) && n == EncoderMode.Native);
        Assert.True(NativeEncoders.TryParse("MANAGED", out var m) && m == EncoderMode.Managed);
        Assert.False(NativeEncoders.TryParse("fast", out _));
        Assert.False(NativeEncoders.TryParse(null, out _));
    }
}
