using System.Diagnostics;
using Osmium.Core.Archives;
using Osmium.Desktop.Archives;

namespace Osmium.Desktop.Tests.Archives;

/// <summary>The archive browser's folders, built once from an archive's items.</summary>
public sealed class ArchiveTreeTests
{
    internal static ArchiveItem File(int i, string path, long? size = 10, DateTime? modified = null) =>
        new(i, path, false, size, null, modified, false, null);

    internal static ArchiveItem Dir(int i, string path) => new(i, path, true, null, null, null, false, null);

    internal static List<ArchiveItem> Items(params string[] paths) =>
        paths.Select((p, i) => p.EndsWith('/') ? Dir(i, p.TrimEnd('/')) : File(i, p)).ToList();

    [Fact]
    public void ImplicitParentsAreMade()
    {
        var t = ArchiveTree.Build(Items("a/b/c/x.txt"));
        var c = t.Find("a/b/c");
        Assert.NotNull(c);
        Assert.Equal("x.txt", Assert.Single(c!.Files).Path.Split('/')[^1]);
        Assert.Equal(3, t.FolderTotal);
        Assert.Equal(1, t.Root.FileCount);
        Assert.Equal(["a", "b", "c"], c.Chain().Select(f => f.Name));
    }

    [Fact]
    public void AnEmptyArchiveHasAnEmptyRoot()
    {
        var t = ArchiveTree.Build([]);
        Assert.Empty(t.List(t.Root));
        Assert.Equal(0L, t.Root.TotalSize);
    }

    [Fact]
    public void ASingleFileSitsAtTheRoot()
    {
        var t = ArchiveTree.Build(Items("only.txt"));
        var row = Assert.Single(t.List(t.Root));
        Assert.Equal("only.txt", row.Name);
        Assert.False(row.IsFolder);
    }

    [Fact]
    public void NamesThatDifferOnlyInCaseBothAppear()
    {
        var t = ArchiveTree.Build(Items("Docs/a.txt", "docs/a.txt", "docs/A.txt"));
        Assert.Equal(2, t.Root.Folders.Count);
        Assert.Equal(2, t.Find("docs")!.Files.Count);
    }

    [Fact]
    public void DuplicatePathsBothAppearByIndex()
    {
        var t = ArchiveTree.Build(Items("x/a.txt", "x/a.txt"));
        var rows = t.List(t.Find("x")!);
        Assert.Equal([0, 1], rows.Select(r => r.Item!.Index));
    }

    [Fact]
    public void UnicodeNamesAreKeptAsStored()
    {
        var t = ArchiveTree.Build(Items("Bücher/日本語.txt", "Bücher/émoji 😀.txt"));
        Assert.Equal(["日本語.txt", "émoji 😀.txt"], t.List(t.Find("Bücher")!).Select(r => r.Name));
    }

    [Fact]
    public void AThousandDeepChainBuildsWithoutRecursion()
    {
        string path = string.Join('/', Enumerable.Range(0, 1000).Select(i => "d" + i)) + "/leaf.txt";
        var t = ArchiveTree.Build(Items(path));
        Assert.Equal(1000, t.FolderTotal);
        var deepest = t.Find(path[..path.LastIndexOf('/')])!;
        Assert.Equal(999, deepest.Depth - 1);
        Assert.Equal(1000, deepest.Chain().Count);
        Assert.Equal(1, t.Root.FileCount);
    }

    [Fact]
    public void DirectoryEntriesMergeWithImplicitFolders()
    {
        var t = ArchiveTree.Build(Items("docs/", "docs/a.txt", "./docs/img/", "docs\\img\\b.png", "empty/"));
        Assert.Equal(["docs", "empty"], t.Root.Folders.Select(f => f.Name));
        var docs = t.Find("docs")!;
        Assert.Single(docs.Entries);
        Assert.Single(t.Find("docs/img")!.Entries);
        Assert.Single(t.Find("docs/img")!.Files);
        Assert.Empty(t.Find("empty")!.Files);
        Assert.Equal(3, t.FolderTotal);
    }

    [Fact]
    public void FolderTotalsAreNullWhenASizeBelowIsUnknown()
    {
        var items = new List<ArchiveItem> { File(0, "a/x", 5), File(1, "a/b/y", null), File(2, "c/z", 7) };
        var t = ArchiveTree.Build(items);
        Assert.Null(t.Find("a")!.TotalSize);
        Assert.Null(t.Find("a/b")!.TotalSize);
        Assert.Equal(7L, t.Find("c")!.TotalSize);
        Assert.Null(t.Root.TotalSize);
        Assert.Equal(3, t.Root.FileCount);
    }

    [Fact]
    public void UnsafeNamesGoToTheirOwnFolderWithTheReason()
    {
        var t = ArchiveTree.Build(Items("ok.txt", "../evil.txt", "/etc/passwd", "C:x.txt", "\\\\host\\share\\a"));
        Assert.NotNull(t.Unsafe);
        Assert.Equal(ArchiveTree.UnsafeFolderName, t.Root.Folders[0].Name);
        Assert.Equal(4, t.Unsafe!.Files.Count);
        Assert.Equal("'..' in the path", t.UnsafeReason(1));
        Assert.Equal("an absolute path", t.UnsafeReason(2));
        Assert.Equal("a path with a drive letter", t.UnsafeReason(3));
        Assert.Equal("a network path", t.UnsafeReason(4));
        Assert.Null(t.UnsafeReason(0));
        Assert.Equal(5, t.FileTotal);
    }

    [Fact]
    public void AFolderListingTouchesOnlyItsChildren()
    {
        var items = new List<ArchiveItem>();
        for (int f = 0; f < 100; f++)
            for (int i = 0; i < 100; i++) items.Add(File(items.Count, $"f{f}/file{i}.txt"));
        var t = ArchiveTree.Build(items);
        long before = Interlocked.Read(ref ArchiveTree.Visited);
        var rows = t.List(t.Find("f7")!);
        long visited = Interlocked.Read(ref ArchiveTree.Visited) - before;
        Assert.Equal(100, rows.Count);
        Assert.InRange(visited, 100, 100 + 200); // other tests may list at the same time; never the whole archive
    }

    [Fact]
    public void TwoHundredThousandItemsBuildOnce()
    {
        var items = new List<ArchiveItem>(200_000);
        for (int i = 0; i < 200_000; i++) items.Add(File(i, $"d{i % 1000}/s{i % 7}/file{i}.bin"));
        var sw = Stopwatch.StartNew();
        var t = ArchiveTree.Build(items);
        sw.Stop();
        TestContext.Current.SendDiagnosticMessage($"200,000 items: tree built in {sw.ElapsedMilliseconds} ms");
        Assert.Equal(200_000, t.Root.FileCount);
        Assert.Equal(8000, t.FolderTotal);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }
}

/// <summary>Names as the browser shows them, and which names extraction refuses.</summary>
public sealed class ArchivePathTests
{
    [Theory]
    [InlineData("a/b/c.txt", "a/b/c.txt")]
    [InlineData("a\\b\\c.txt", "a/b/c.txt")]
    [InlineData("./a/b", "a/b")]
    [InlineData("././a", "a")]
    [InlineData("a//b/./c", "a/b/c")]
    [InlineData("a/b/", "a/b")]
    [InlineData("./", "")]
    [InlineData("", "")]
    [InlineData(".hidden", ".hidden")]
    public void Normalise(string stored, string shown) => Assert.Equal(shown, ArchivePath.Normalise(stored));

    [Theory]
    [InlineData("../x", "'..' in the path")]
    [InlineData("a/../../x", "'..' in the path")]
    [InlineData("/abs", "an absolute path")]
    [InlineData("\\abs", "an absolute path")]
    [InlineData("C:x", "a path with a drive letter")]
    [InlineData("c:\\x", "a path with a drive letter")]
    [InlineData("\\\\host\\share", "a network path")]
    [InlineData("//host/share", "a network path")]
    [InlineData("a/b..c/d", null)]
    [InlineData("..x", null)]
    [InlineData("docs/a.txt", null)]
    public void Unsafe(string stored, string? why) => Assert.Equal(why, ArchivePath.IsUnsafe(stored));

    [Theory]
    [InlineData("a.TXT", ".txt")]
    [InlineData("a.tar.gz", ".gz")]
    [InlineData("noext", "")]
    [InlineData(".bashrc", "")]
    [InlineData("x.pdf. ", ".pdf")]
    public void Extension(string name, string ext) => Assert.Equal(ext, ArchivePath.ExtensionOf(name));
}

/// <summary>Natural order and the browser's sorts.</summary>
public sealed class NaturalOrderTests
{
    [Fact]
    public void NumbersCompareByValue()
    {
        var names = new List<string> { "file10.txt", "file2.txt", "File1.txt", "file02.txt", "a", "file100.txt" };
        names.Sort(NaturalOrder.Instance);
        Assert.Equal("a", names[0]);
        Assert.Equal("File1.txt", names[1]);
        Assert.True(names.IndexOf("file2.txt") < names.IndexOf("file10.txt"));
        Assert.True(names.IndexOf("file10.txt") < names.IndexOf("file100.txt"));
    }

    [Fact]
    public void TheFallbackComparesDigitRunsByValue()
    {
        Assert.True(NaturalOrder.ByDigitRuns("file2", "file10") < 0);
        Assert.True(NaturalOrder.ByDigitRuns("file10", "file9") > 0);
        Assert.True(NaturalOrder.ByDigitRuns("File2", "file2") == 0);
        Assert.True(NaturalOrder.ByDigitRuns("a1b2", "a1b10") < 0);
        Assert.True(NaturalOrder.ByDigitRuns("x", "x1") < 0);
    }

    [Fact]
    public void CaseOnlyDifferencesTieBreakOrdinally()
    {
        Assert.NotEqual(0, NaturalOrder.Instance.Compare("A.txt", "a.txt"));
        Assert.Equal(0, NaturalOrder.Instance.Compare("a.txt", "a.txt"));
    }

    [Theory]
    [InlineData(RowSort.Name, false)]
    [InlineData(RowSort.Name, true)]
    [InlineData(RowSort.Size, false)]
    [InlineData(RowSort.Size, true)]
    [InlineData(RowSort.Modified, true)]
    [InlineData(RowSort.Type, true)]
    public void FoldersComeFirstInEveryOrder(RowSort sort, bool descending)
    {
        var items = new List<ArchiveItem>
        {
            ArchiveTreeTests.File(0, "z.txt", 1), ArchiveTreeTests.File(1, "b/x", 1000), ArchiveTreeTests.File(2, "a.bin", 50),
            ArchiveTreeTests.File(3, "c/y", 2),
        };
        var t = ArchiveTree.Build(items);
        var sorted = RowOrder.Sort(t.List(t.Root), sort, descending);
        Assert.True(sorted[0].IsFolder && sorted[1].IsFolder);
        Assert.False(sorted[2].IsFolder || sorted[3].IsFolder);
    }

    [Fact]
    public void SortingIsStableForEqualKeys()
    {
        var items = Enumerable.Range(0, 20).Select(i => ArchiveTreeTests.File(i, $"n{i}", 5)).ToList();
        var t = ArchiveTree.Build(items);
        var bySize = RowOrder.Sort(RowOrder.Sort(t.List(t.Root), RowSort.Name, false), RowSort.Size, false);
        Assert.Equal(RowOrder.Sort(t.List(t.Root), RowSort.Name, false).Select(r => r.Name), bySize.Select(r => r.Name));
    }
}

/// <summary>Search across the archive.</summary>
public sealed class ItemFilterTests
{
    private static ArchiveTree Tree() => ArchiveTree.Build(ArchiveTreeTests.Items(
        "docs/report.txt", "docs/img/a.png", "docs/img/b.PNG", "src/file10.txt", "src/file2.txt", "README"));

    [Fact]
    public void SubstringIgnoresCase()
    {
        var r = ItemFilter.Run(Tree(), "FILE1", TestContext.Current.CancellationToken);
        var row = Assert.Single(r.Rows);
        Assert.Equal("file10.txt", row.Name);
        Assert.Equal("src", row.Parent.Path);
    }

    [Fact]
    public void GlobMatchesWholeNames()
    {
        var r = ItemFilter.Run(Tree(), "*.txt", TestContext.Current.CancellationToken);
        Assert.Equal(3, r.Total);
        Assert.Equal(2, ItemFilter.Run(Tree(), "*.png", TestContext.Current.CancellationToken).Total);
        Assert.Equal(2, ItemFilter.Run(Tree(), "file?*.txt", TestContext.Current.CancellationToken).Total);
        Assert.Single(ItemFilter.Run(Tree(), "?.png", TestContext.Current.CancellationToken).Rows, x => x.Name == "a.png");
    }

    [Fact]
    public void FoldersMatchByName()
    {
        var r = ItemFilter.Run(Tree(), "img", TestContext.Current.CancellationToken);
        Assert.True(Assert.Single(r.Rows).IsFolder);
    }

    [Fact]
    public void NoMatchIsEmpty()
    {
        Assert.Equal(0, ItemFilter.Run(Tree(), "nothing-like-this", TestContext.Current.CancellationToken).Total);
        Assert.Equal(0, ItemFilter.Run(Tree(), "  ", TestContext.Current.CancellationToken).Total);
    }

    [Fact]
    public void ResultsAreCappedAndTheRestCounted()
    {
        var items = Enumerable.Range(0, 25_000).Select(i => ArchiveTreeTests.File(i, $"d{i % 10}/f{i}.txt")).ToList();
        var r = ItemFilter.Run(ArchiveTree.Build(items), "*.txt", TestContext.Current.CancellationToken);
        Assert.Equal(ItemFilter.MaxShown, r.Rows.Count);
        Assert.Equal(15_000, r.More);
    }

    [Fact]
    public void ASearchCanBeCancelled()
    {
        var items = Enumerable.Range(0, 50_000).Select(i => ArchiveTreeTests.File(i, $"f{i}.txt")).ToList();
        var t = ArchiveTree.Build(items);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ItemFilter.Run(t, "f", cts.Token));
    }
}

/// <summary>What the selection bar says.</summary>
public sealed class SelectionSummaryTests
{
    [Fact]
    public void FilesAndFoldersCountByContents()
    {
        var t = ArchiveTree.Build([ArchiveTreeTests.File(0, "a.txt", 1024), ArchiveTreeTests.File(1, "d/x", 2048), ArchiveTreeTests.File(2, "d/e/y", 1024 * 1024)]);
        var s = SelectionSummary.Of(t.List(t.Root));
        Assert.Equal(3, s.Files);
        Assert.Equal("3 files, 1 MB selected", s.Text);
    }

    [Fact]
    public void UnknownSizesSaySo()
    {
        var t = ArchiveTree.Build([ArchiveTreeTests.File(0, "a.txt", null)]);
        Assert.Equal("1 file (size unknown) selected", SelectionSummary.Of(t.List(t.Root)).Text);
    }

    [Fact]
    public void NothingSelectedSaysNothing() => Assert.Equal("", SelectionSummary.Of([]).Text);

    [Theory]
    [InlineData(0, "0 bytes")]
    [InlineData(1, "1 byte")]
    [InlineData(1023, "1,023 bytes")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(13002342, "12.4 MB")]
    [InlineData(5368709120, "5 GB")]
    public void Sizes(long bytes, string text) => Assert.Equal(text, Amounts.Size(bytes));
}
