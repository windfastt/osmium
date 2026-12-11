using Osmium.Testing;

namespace Osmium.Core.Tests;

/// <summary>The tests' temporary folders are new each time and are removed whole, read-only parts included, without
/// following a link out of them.</summary>
public class TestFolderTests
{
    [Fact]
    public void EachFolderIsNewAndEmpty()
    {
        string a = TestFolder.Create("osm-folder-"), b = TestFolder.Create("osm-folder-");
        try
        {
            Assert.NotEqual(Path.GetFullPath(a), Path.GetFullPath(b));
            Assert.Empty(Directory.EnumerateFileSystemEntries(a));
            Assert.StartsWith("osm-folder-", Path.GetFileName(a));
        }
        finally
        {
            TestFolder.Delete(a);
            TestFolder.Delete(b);
        }
        Assert.False(Directory.Exists(a));
    }

    [Fact]
    public void ReadOnlyFilesAndFoldersAreRemoved()
    {
        string root = TestFolder.Create("osm-folder-");
        string sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(sub);
        string file = Path.Combine(sub, "desktop.ini");
        File.WriteAllText(file, "[.ShellClassInfo]");
        File.SetAttributes(file, FileAttributes.ReadOnly | FileAttributes.Hidden);
        File.SetAttributes(sub, FileAttributes.Directory | FileAttributes.ReadOnly);
        TestFolder.Delete(root);
        Assert.False(Directory.Exists(root));
        TestFolder.Delete(root); // a folder already gone is no error
    }

    [Fact]
    public void ALinkIsRemovedNotFollowed()
    {
        string root = TestFolder.Create("osm-folder-"), outside = TestFolder.Create("osm-outside-");
        try
        {
            string kept = Path.Combine(outside, "kept.txt");
            File.WriteAllText(kept, "outside the folder");
            File.SetAttributes(kept, FileAttributes.ReadOnly);
            try { Directory.CreateSymbolicLink(Path.Combine(root, "link"), outside); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Assert.Skip("this account cannot make symbolic links (Windows without developer mode): " + e.Message);
            }
            File.SetAttributes(root, FileAttributes.Directory | FileAttributes.ReadOnly); // so that the first try fails on Windows
            TestFolder.Delete(root);
            Assert.False(Directory.Exists(root));
            Assert.True(File.Exists(kept));
            Assert.True(File.GetAttributes(kept).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            if (File.Exists(Path.Combine(outside, "kept.txt"))) File.SetAttributes(Path.Combine(outside, "kept.txt"), FileAttributes.Normal);
            TestFolder.Delete(outside);
        }
    }
}
