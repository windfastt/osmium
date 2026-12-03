using System.Text;
using Osmium.Core.Archives;

namespace Osmium.Core.Tests.Foreign;

/// <summary>Well-formed archives as common tools write them list and extract as those tools do.</summary>
public class OrdinaryArchiveTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Hello = Encoding.ASCII.GetBytes("hello\n");

    [Fact]
    public void ATarWithADotRootFolderExtractsItsFile()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "dot.tar", ForeignData.Tar([("./", []), ("./hello.txt", Hello)]));
        using var s = ArchiveSources.Open(path, null, Ct);
        string dest = t.Sub("out");
        var r = s.Extract(dest, new ArchiveExtractRequest(), null, Ct);
        Assert.Empty(r.Errors);
        Assert.Equal(0, r.LeftOut);
        Assert.Equal(1, r.FilesOk);
        Assert.Equal(Hello, File.ReadAllBytes(Path.Combine(dest, "hello.txt")));
    }

    [Fact]
    public void AZipWithADotRootFolderExtractsItsFile()
    {
        var z = new ZipCraft();
        z.Add("./", []);
        z.Add("./hello.txt", Hello);
        using var t = new TempDir();
        string path = ForeignData.Write(t, "dot.zip", z.Build());
        using var s = ArchiveSources.Open(path, null, Ct);
        string dest = t.Sub("out");
        var r = s.Extract(dest, new ArchiveExtractRequest(), null, Ct);
        Assert.Empty(r.Errors);
        Assert.Equal(0, r.LeftOut);
        Assert.Equal(Hello, File.ReadAllBytes(Path.Combine(dest, "hello.txt")));
    }

    [Fact]
    public void AFileEntryNamedDotIsStillRefused()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "dotfile.tar", ForeignData.Tar([(".", Hello), ("hello.txt", Hello)]));
        using var s = ArchiveSources.Open(path, null, Ct);
        var r = s.Extract(t.Sub("out"), new ArchiveExtractRequest(), null, Ct);
        Assert.Equal(1, r.SkippedUnsafe);
        Assert.Equal(1, r.FilesOk);
    }
}
