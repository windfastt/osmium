using System.Reflection;
using System.Runtime.InteropServices;
using Osmium.Core.IO;
using Osmium.Testing;

namespace Osmium.Core.Tests;

/// <summary>System libraries are looked for in System32 only, and the find-data import reads Windows' own layout.</summary>
public class LibrarySearchTests
{
    [Fact]
    public void EveryImportOfTheEngineIsLookedForInSystem32Only()
    {
        var attribute = typeof(FileStat).Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
        Assert.NotNull(attribute);
        Assert.Equal(DllImportSearchPath.System32, attribute.Paths);
    }

    [Fact]
    public void TheFindDataHasWindowsLayout()
    {
        // WIN32_FIND_DATAW: 11 four-byte fields, then 260 and 14 UTF-16 code units, copied as they are (blittable).
        Assert.Equal(11 * 4 + (260 + 14) * 2, System.Runtime.CompilerServices.Unsafe.SizeOf<FileStat.Win32FindData>());
        Assert.Equal(11 * 4 + (260 + 14) * 2, Marshal.SizeOf<FileStat.Win32FindData>());
        Assert.False(System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<FileStat.Win32FindData>());
    }

    [Fact]
    public void AFindHandleOfMinusOneOrZeroIsInvalid()
    {
        using var empty = new FileStat.FindHandle();
        Assert.True(empty.IsInvalid);
    }

    [Fact]
    public void APlainFileOrFolderIsNoNameSurrogateAndAMissingOneFailsClosed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "FindFirstFileW and reparse tags are Windows'.");
        string root = TestFolder.Create("osmium-find-");
        try
        {
            string file = Path.Combine(root, "plain.txt");
            File.WriteAllText(file, "x");
            string folder = Path.Combine(root, "sub");
            Directory.CreateDirectory(folder);
            // Many times over: a search handle left open would keep the folder from being deleted below.
            for (int i = 0; i < 2000; i++)
            {
                Assert.False(FileStat.IsNameSurrogate(file));
                Assert.False(FileStat.IsNameSurrogate(folder));
            }
            Assert.True(FileStat.IsNameSurrogate(Path.Combine(root, "missing")));
            Directory.Delete(folder);
            File.Delete(file);
        }
        finally { TestFolder.Delete(root); }
    }
}
