using Osmium.Core.Container;

namespace Osmium.Core.Tests;

/// <summary>Writing an .osa never fails at the end over its name, a file time or the file list.</summary>
public sealed class OsaWriterEndTests
{
    [Fact]
    public void ATemporaryNameFitsWhenTheArchiveNameHas250Characters()
    {
        using var t = new TempDir();
        string path = t.Sub(new string('z', 246) + ".osa");
        var files = SpareArchives.Files(2, 1000);
        SpareArchives.Write(path, files);
        using (var r = OsaReader.Open(path)) Assert.Equal(files.Count + 1, r.Entries.Count);
        Assert.Equal([Path.GetFullPath(path)], Directory.GetFiles(t.Path).Select(Path.GetFullPath));
    }
}
