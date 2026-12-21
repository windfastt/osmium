using System.Runtime.InteropServices;
using Osmium.Core.Planning;

namespace Osmium.Core.Tests;

/// <summary>What the scan takes in from unusual trees: very deep ones, cloud files, names that are not valid Unicode and
/// hard links changed through another name.</summary>
public class ScannerTreeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void AVeryDeepTreeIsScannedOnASmallStack()
    {
        using var t = new TempDir();
        string root = t.Sub("deep"), dir = root;
        const int Depth = 1000;
        for (int i = 0; i < Depth; i++) dir = Path.Combine(dir, "d");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "leaf.txt"), "x");
        File.WriteAllText(Path.Combine(root, "top.txt"), "y");

        ScanResult? scan = null;
        // A walk that recursed once per level would overflow this stack and end the process.
        var thread = new Thread(() => scan = Scanner.Scan([root], ct: Ct), 256 * 1024);
        thread.Start();
        thread.Join();

        Assert.NotNull(scan);
        Assert.Equal(["deep/" + string.Join('/', Enumerable.Repeat("d", Depth)) + "/leaf.txt", "deep/top.txt"], scan!.Files.Select(f => f.RelPath));
        Assert.Equal(Depth + 1, scan.Dirs.Count);
    }

    [Fact]
    public void OnlyAReparsePointThatIsANameSurrogateIsLeftOutAsALink()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Reparse tags exist on Windows only; the symbolic link tests cover the other systems.");
        using var t = new TempDir();
        string root = t.Sub("in"), plain = Path.Combine(root, "plain"), surrogate = Path.Combine(root, "surrogate");
        Directory.CreateDirectory(plain);
        Directory.CreateDirectory(surrogate);
        // Tags no driver handles: one a name surrogate, as links are; one not, as cloud files (OneDrive) are.
        const uint PlainTag = 0x00001234, SurrogateTag = 0x20001234;
        try
        {
            if (!ExtractSafetyTests.ReparseTag(plain, PlainTag, set: true) || !ExtractSafetyTests.ReparseTag(surrogate, SurrogateTag, set: true))
                Assert.Skip("A reparse point with a tag of its own could not be set here (it may need administrator rights).");

            var scan = Scanner.Scan([root], ct: Ct);

            Assert.Contains("in/plain", scan.Dirs.Select(d => d.RelPath));
            Assert.DoesNotContain("in/surrogate", scan.Dirs.Select(d => d.RelPath));
            Assert.Contains($"{surrogate}: junction/symlink not followed", scan.Skipped);
        }
        finally
        {
            ExtractSafetyTests.ReparseTag(plain, PlainTag, set: false);
            ExtractSafetyTests.ReparseTag(surrogate, SurrogateTag, set: false);
        }
    }

    [Fact]
    public void ANameThatIsNotValidUnicodeIsLeftOutWithAWarning()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows names can hold half a surrogate pair; other systems store bytes.");
        using var t = new TempDir();
        string root = t.Sub("in");
        Directory.CreateDirectory(root);
        string bad = Path.Combine(root, "a\uD800.txt");
        File.WriteAllText(bad, "x");
        File.WriteAllText(Path.Combine(root, "b.txt"), "y");

        var scan = Scanner.Scan([root], ct: Ct);

        Assert.Equal(["in/b.txt"], scan.Files.Select(f => f.RelPath));
        Assert.Contains($"{bad}: its name is not valid Unicode, left out", scan.Skipped);
    }

    [Fact]
    public void AnInputWhoseOwnNameIsNotValidUnicodeIsLeftOutWithAWarning()
    {
        // On Windows these are two files; elsewhere the name is stored as UTF-8, so both name one file. Either way the
        // two names would be written as the same bytes.
        using var t = new TempDir();
        string root = t.Sub("in");
        Directory.CreateDirectory(root);
        string high = Path.Combine(root, "x\uD800"), low = Path.Combine(root, "x\uDC00");
        File.WriteAllText(high, "a");
        File.WriteAllText(low, "b");

        var scan = Scanner.Scan([high, low], ct: Ct);

        Assert.Empty(scan.Files);
        Assert.Contains($"{Path.GetFullPath(high)}: its name is not valid Unicode, left out", scan.Skipped);
        Assert.Contains($"{Path.GetFullPath(low)}: its name is not valid Unicode, left out", scan.Skipped);
    }

    [Fact]
    public async Task AHardLinkChangedThroughAnotherNameIsArchivedWithItsNewContent()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs NTFS hard links, whose folder entries keep their own size and time.");
        using var t = new TempDir();
        string root = t.Sub("in"), a = Path.Combine(root, "a.bin"), b = Path.Combine(root, "b.bin");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(a, new byte[1000]);
        Assert.True(CreateHardLinkW(b, a, IntPtr.Zero), "a hard link could not be made");
        var data = Synthetic.Text(50_000, seed: 7);
        File.WriteAllBytes(a, data);

        var scan = Scanner.Scan([root], ct: Ct);
        var plan = await new Planner(PlannerFixtures.Options(Profile.Fast, null)).BuildAsync(scan, Ct);
        var r = await ArchiveBuilder.BuildAsync(plan, new BuildOptions { OutputPath = t.Sub("a.osa"), MemoryBudget = 2L << 30 }, Ct);

        using var reader = Osmium.Core.Container.OsaReader.Open(r.Path);
        var res = Osmium.Core.Container.Extractor.Extract(reader, t.Sub("out"), null, null, null, Ct);
        Assert.Empty(res.Errors);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(t.Sub("out"), "in", "a.bin")));
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(t.Sub("out"), "in", "b.bin")));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newFile, string existingFile, IntPtr security);
}
