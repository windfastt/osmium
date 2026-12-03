using System.Diagnostics;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Core.Archives;
using Osmium.Core.Planning;
using Osmium.Desktop.Archives;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;
using Osmium.Ui.Archives;
using Osmium.Ui.Controls;
using Osmium.Ui.Pages;
using Osmium.Ui.SelfTest;
using Osmium.Desktop.Theming;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Tests.Archives;

/// <summary>Shared files of the Archives page tests: the nested archive and the temporary folders.</summary>
public sealed class ArchivesFixture : IDisposable
{
    public string Root { get; } = TestFolder.Create("osm-archpage-");
    private readonly Lazy<string> _nested;

    public ArchivesFixture()
    {
        Directory.CreateDirectory(Root);
        // Built off the UI thread: its awaits must not wait for the headless dispatcher.
        _nested = new Lazy<string>(() => Task.Run(() => ArchiveSamples.NestedAsync(Root, CancellationToken.None)).GetAwaiter().GetResult());
        ArchiveTemp.Override = (Path.Combine(Root, "tmp"), Path.Combine(Root, "kept"));
    }

    public string Nested => _nested.Value;

    public void Dispose()
    {
        ArchiveTemp.Reset();
        TestFolder.Delete(Root);
    }
}

/// <summary>
/// The Archives page, headless: the nested archive's folders, search, natural sort, Extract selected as a job, open a
/// file through the launch seam, drag and copy through their seams, a damaged .osa and Recover files, the empty
/// states, the dialogs and the scale cases. Renders are written when OSMIUM_UI_SHOTS is set; times are logged.
/// </summary>
public sealed class ArchivesPageTests(ArchivesFixture fx, ITestOutputHelper output) : IClassFixture<ArchivesFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The page in the main window at the self-test's size (1040 × 760), on the Archives page.</summary>
    private static (ArchivesPage Page, Window Window) Page(ThemeVariant? theme = null, double width = 1040, double height = 760, double scale = 1.0)
    {
        var main = new Osmium.Ui.Shell.MainWindow { Width = width, Height = height, RequestedThemeVariant = theme ?? ThemeVariant.Light };
        main.Navigate(Osmium.Ui.Shell.PageNames.Archives);
        Render.Show(main, scale);
        Pump();
        return (main.ArchivesPage, main);
    }

    private static async Task Settle(Task t)
    {
        var until = DateTime.UtcNow.AddSeconds(60);
        while (!t.IsCompleted)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        await t;
        Pump();
    }

    private static ArchiveRow Row(ArchivesPage p, string name) => p.FileList.Rows.Cast<ArchiveRow>().First(r => r.Name == name);

    private static List<string> Names(ArchivesPage p) => p.FileList.Rows.Cast<ArchiveRow>().Select(r => r.Name).ToList();

    /// <summary>The page and its dialogs are strict: any layout finding fails.</summary>
    private void Audit(Visual root, string what)
    {
        // The kit's scroll bar arrows overflow their 8-DIP track by design of its template (a kit finding, reported).
        var findings = LayoutAudit.Run(root).Where(f => !f.Contains("ScrollBar#PART_VerticalScrollBar", StringComparison.Ordinal)
            && !f.Contains("ScrollBar#PART_HorizontalScrollBar", StringComparison.Ordinal)).ToList();
        foreach (var problem in findings) output.WriteLine($"layout ({what}): {problem}");
        Assert.True(findings.Count == 0, $"{what}: " + string.Join(Environment.NewLine, findings));
    }

    private static int RealizedRows(ArchivesPage p) => p.FileList.GetVisualDescendants().OfType<ListBoxItem>().Count();
    private static int RealizedTreeItems(ArchivesPage p) => p.FolderTree.GetVisualDescendants().OfType<ListBoxItem>().Count();

    // ------------------------------------------------------------------ nothing open

    [Fact]
    public Task NothingOpenShowsTheFormatsAndAnInvitation() => Headless.Run(() =>
    {
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark, Tokens.HighContrast })
        {
            var (p, w) = Page(theme);
            Assert.StartsWith("ARCHIVES · .OSA · ZIP · 7Z · TAR · GZ · BZ2 · XZ · ZST", p.Header.Spec!.ToUpperInvariant());
            Assert.Equal("No archive open", p.Empty.Title);
            Assert.Equal("Drop an archive here, or choose Open. Osmium reads .osa, ZIP, 7z, TAR and compressed files (.gz, .bz2, .xz, .zst).", p.Empty.Hint);
            Assert.Equal("Open…", p.Empty.ActionText);
            Assert.True(p.Empty.IsEffectivelyVisible);
            Assert.False(p.ExtractAllButton.IsEnabled);
            Assert.False(p.Summary.IsVisible);
            var frame = Render.Frame(w);
            Render.AssertToken(frame, w, new Point(4, 4), ColorToken.Page, "page background");
            Audit(w, "empty");
            Render.Shoot(w, "page-archives-empty");
            p.CanDrop([fx.Nested]);
            Assert.Equal("Release to open", p.Empty.ShownTitle);
            p.Drop([]);
            w.Close();
        }
    });

    // ------------------------------------------------------------------ the nested archive

    [Fact]
    public Task TheNestedArchiveShowsFoldersPathAndTiles() => Headless.Run(async () =>
    {
        foreach (var (theme, scale) in new[] { (ThemeVariant.Light, 1.0), (ThemeVariant.Dark, 1.0), (Tokens.HighContrast, 1.0), (ThemeVariant.Light, 1.5), (ThemeVariant.Light, 2.0) })
        {
            var (p, w) = Page(theme, scale: scale);
            await Settle(p.OpenArchiveAsync(fx.Nested));
            Assert.NotNull(p.Shown);
            var top = Names(p);
            Assert.Equal(["docs", "empty", "src"], top.Take(3));
            Assert.Equal(ArchiveSamples.NestedTop.Order(StringComparer.Ordinal), top.Order(StringComparer.Ordinal));
            Assert.True(top.IndexOf("file2.txt") < top.IndexOf("file10.txt"));
            string spec = p.Header.Spec!.ToUpperInvariant();
            Assert.StartsWith("ARCHIVE · .OSA · 11 FILES · ", spec);
            Assert.Contains(" → ", spec);
            Assert.Matches(@"^11 files in 7 folders · 7\.\d KB → 1\.\d KB \(\d+ %\)$", p.SummaryCounts.Text);
            Assert.Equal("Balanced (ppmd)", p.SummaryMethod.Text);
            Assert.Null(p.Header.Lede);
            Assert.True(p.SummaryBar.IsVisible);
            Assert.Equal("nested.osa", p.ArchiveName.Text);

            var docs = p.Shown!.Tree.Find("docs")!;
            p.EnterFolder(docs);
            Pump();
            Assert.Equal(["img", "readme.txt"], Names(p));
            Assert.Same(docs, p.FolderTree.SelectedNode?.Value);
            Assert.Equal(["Go to nested.osa", "Go to docs"], p.PathBarControl.Shown);
            Assert.Equal("2 items in this folder", p.SelectionLine);
            Assert.Equal("Files in docs", p.FileList.ListName);
            Audit(w, "folder");
            Render.Shoot(w, "page-archives-folder");
            if (theme == ThemeVariant.Light && scale == 1.0)
            {
                var frame = Render.Frame(w);
                Render.AssertToken(frame, w, new Point(4, 4), ColorToken.Page, "page");
                var card = p.Browser.TranslatePoint(new Point(3, p.Browser.Bounds.Height / 2), w)!.Value;
                Render.AssertToken(frame, w, card, ColorToken.Card, "browser card");
                var names = Render.Automation(p).Select(a => a.Name).ToList();
                Assert.Contains("Folders in the archive", names);
                Assert.Contains("Files in docs", names);
                Assert.Contains("Path in the archive", names);
                Assert.Contains("Search the archive", names);
                Assert.Contains("Go to docs", names);
                Assert.Contains(names, n => n.StartsWith("img", StringComparison.Ordinal));
            }
            p.CloseArchive();
            w.Close();
        }
    });

    [Fact]
    public Task NavigationKeysAndHistory() => Headless.Run(async () =>
    {
        var (p, w) = Page();
        await Settle(p.OpenArchiveAsync(fx.Nested));
        var t = p.Shown!.Tree;
        p.EnterFolder(t.Find("src")!);
        p.EnterFolder(t.Find("src/a")!);
        p.EnterFolder(t.Find("src/a/b/c")!);
        Assert.Equal(["Go to nested.osa", "Go to src", "Go to a", "Go to b", "Go to c"], p.PathBarControl.Shown);
        p.GoBack();
        Assert.Equal("src/a", p.CurrentFolder!.Path);
        p.GoForward();
        Assert.Equal("src/a/b/c", p.CurrentFolder!.Path);
        p.GoUp();
        Assert.Equal("src/a/b", p.CurrentFolder!.Path);
        Assert.Equal("c", ((ArchiveRow)p.FileList.SelectedItem!).Name);
        // Tree to list: choosing a folder in the tree shows it.
        var root = p.FolderTree.VisibleNodes[0];
        p.FolderTree.SelectedNode = root;
        Pump();
        Assert.Same(t.Root, p.CurrentFolder);
        // Enter on a folder row enters it.
        await Settle(p.ActivateAsync(Row(p, "docs")));
        Assert.Equal("docs", p.CurrentFolder!.Path);
        p.GoUp();
        Assert.Same(t.Root, p.CurrentFolder);
        p.EnterFolder(t.Find("empty")!);
        Assert.Equal("This folder is empty", p.Empty.Title);
        Assert.True(p.Empty.IsVisible);
        p.CloseArchive();
        w.Close();
    });

    // ------------------------------------------------------------------ search and sort

    [Fact]
    public Task SearchFindsNamesAcrossTheArchive() => Headless.Run(async () =>
    {
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var (p, w) = Page(theme);
            await Settle(p.OpenArchiveAsync(fx.Nested));
            await Settle(p.SearchNowAsync("file1"));
            var row = Assert.Single(p.FileList.Rows.Cast<ArchiveRow>());
            Assert.Equal("file10.txt", row.Name);
            Assert.Contains(p.FileList.Columns, c => c.Header == "Folder");
            await Settle(p.SearchNowAsync("photo*"));
            Assert.Equal(3, p.FileList.Rows.Count);
            Assert.Equal("3 matches", p.SelectionLine);
            Audit(w, "search");
            Render.Shoot(w, "page-archives-search");
            await Settle(p.SearchNowAsync("nothing-here"));
            Assert.Equal("Nothing matches 'nothing-here'", p.Empty.Title);
            Assert.Equal("Search looks at every name in the archive. Press Esc to clear.", p.Empty.Hint);
            // Enter on a result opens its folder with the item selected.
            await Settle(p.SearchNowAsync("readme"));
            await Settle(p.ActivateAsync((ArchiveRow)p.FileList.Rows[0]));
            Assert.Equal("docs", p.CurrentFolder!.Path);
            Assert.Equal("readme.txt", ((ArchiveRow)p.FileList.SelectedItem!).Name);
            Assert.Null(p.SearchResults);
            p.CloseArchive();
            w.Close();
        }
    });

    [Fact]
    public Task SortingIsNaturalWithFoldersFirst() => Headless.Run(async () =>
    {
        var (p, w) = Page();
        await Settle(p.OpenArchiveAsync(fx.Nested));
        var name = p.FileList.Columns.First(c => c.Header == "Name");
        p.FileList.SortBy(name, descending: false);
        var names = Names(p);
        Assert.True(names.IndexOf("file2.txt") < names.IndexOf("file10.txt"));
        p.FileList.SortBy(name, descending: true);
        names = Names(p);
        Assert.Equal(["src", "empty", "docs"], names.Take(3));
        Assert.True(names.IndexOf("file10.txt") < names.IndexOf("file2.txt"));
        var size = p.FileList.Columns.First(c => c.Header == "Size");
        p.FileList.SortBy(size, descending: false);
        Assert.All(p.FileList.Rows.Cast<ArchiveRow>().Take(3), r => Assert.True(r.IsFolder));
        // The sort stays when the folder changes.
        p.EnterFolder(p.Shown!.Tree.Find("docs/img")!);
        Assert.Equal(["photo1.png", "photo2.png", "photo10.png"], Names(p));
        p.FileList.SortBy(size, descending: true);
        Assert.Equal(["photo10.png", "photo2.png", "photo1.png"], Names(p));
        p.FileList.SortBy(name, descending: false);
        Assert.Equal(["photo1.png", "photo2.png", "photo10.png"], Names(p));
        p.CloseArchive();
        w.Close();
    });

    // ------------------------------------------------------------------ the browser is the page

    [Fact]
    public Task TheBrowserShowsAtLeastTenRowsAndNothingIsClipped() => Headless.Run(async () =>
    {
        string path = Path.Combine(fx.Root, "flat.osa");
        if (!File.Exists(path)) ArchiveSamples.Flat(path);
        ArchiveTemp.Reset(); // copies other tests changed would add their banner: the rows are counted without one
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var (p, w) = Page(theme);
            await Settle(p.OpenArchiveAsync(path));
            p.EnterFolder(p.Shown!.Tree.Find("all")!);
            Pump();
            var rows = p.FileList.GetVisualDescendants().OfType<ListBoxItem>()
                .Where(i => i.IsEffectivelyVisible && i.TranslatePoint(new Point(0, 0), p.FileList.Inner) is { } at
                    && at.Y >= -0.5 && at.Y + i.Bounds.Height <= p.FileList.Inner.Bounds.Height + 0.5).ToList();
            output.WriteLine($"{Render.Suffix(w)}: {rows.Count} whole rows, browser card {p.Browser.Bounds.Height:0} DIPs high");
            Assert.True(rows.Count >= 10, $"only {rows.Count} rows show");
            // The tree's first row lies inside the card, below its top edge.
            var first = p.FolderTree.GetVisualDescendants().OfType<ListBoxItem>().First();
            double top = first.TranslatePoint(new Point(0, 0), p.Browser)!.Value.Y;
            Assert.True(top >= 15.5, $"the tree's first row starts at {top:0.#} in the card");
            Audit(w, "flat folder");
            p.CloseArchive();
            w.Close();
        }
    });

    [Fact]
    public Task TheNarrowWindowCollapsesTheTree() => Headless.Run(async () =>
    {
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var (p, w) = Page(theme, width: 900, height: 600);
            await Settle(p.OpenArchiveAsync(fx.Nested));
            p.EnterFolder(p.Shown!.Tree.Find("docs/img")!);
            Pump();
            Assert.False(p.FolderTree.IsVisible);
            Assert.True(p.FoldersToggle.IsVisible);
            Assert.DoesNotContain(p.FileList.Columns, c => c.Header == "Method");
            Audit(w, "narrow");
            Render.Shoot(w, "page-archives-narrow");
            p.FoldersToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Assert.True(p.FolderTree.IsVisible);
            p.CloseArchive();
            w.Close();
        }
    });

    [Fact]
    public Task AnEncryptedArchiveBeforeItsPasswordIsChecked() => Headless.Run(async () =>
    {
        string archive = Path.Combine(fx.Root, "secret.osa");
        if (!File.Exists(archive))
        {
            string src = Path.Combine(fx.Root, "secret-src");
            Directory.CreateDirectory(src);
            File.WriteAllText(Path.Combine(src, "secret.txt"), "the secret");
            await Task.Run(async () =>
            {
                var scan = Scanner.Scan([Path.Combine(src, "secret.txt")], null, Ct);
                var plan = await new Planner(new PlanOptions { Profile = Profile.ByName("store"), MemoryBudget = 1L << 30, Threads = 2 }).BuildAsync(scan, Ct);
                await ArchiveBuilder.BuildAsync(plan, new BuildOptions
                {
                    OutputPath = archive, Password = "pw", Kdf = Osmium.Core.Crypto.KdfPresets.Floor, MemoryBudget = 1L << 30, Threads = 2,
                }, Ct);
            });
        }
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            using var asked = new ManualResetEventSlim();
            using var answer = new ManualResetEventSlim();
            ArchivesPage.PasswordOverride = _ => { asked.Set(); answer.Wait(TimeSpan.FromSeconds(30)); return "pw"; };
            try
            {
                var (p, w) = Page(theme);
                var open = p.OpenArchiveAsync(archive);
                var until = DateTime.UtcNow.AddSeconds(30);
                while (!asked.IsSet && DateTime.UtcNow < until) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); }
                Pump();
                Assert.Equal("Encrypted: password not yet checked · Checking the password…", p.ProgressText.Text);
                Assert.Equal("Opening the archive", p.Empty.Title);
                Assert.DoesNotContain(p.Tags.Children.OfType<Tag>(), t => t.Text == "Encrypted");
                Audit(w, "encrypted, unchecked");
                Render.Shoot(w, "page-archives-encrypted-unchecked");
                answer.Set();
                await Settle(open);
                Assert.Contains(p.Tags.Children.OfType<Tag>(), t => t.Text == "Encrypted");
                p.CloseArchive();
                w.Close();
            }
            finally { ArchivesPage.PasswordOverride = null; }
        }
    });

    [Fact]
    public Task DetailsShowTheTilesAndProperties() => Headless.Run(async () =>
    {
        var (p, w) = Page();
        await Settle(p.OpenArchiveAsync(fx.Nested));
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark, Tokens.HighContrast })
        {
            var d = new ArchiveDetailsDialog(p.Shown!) { RequestedThemeVariant = theme };
            Render.Show(d);
            var tiles = d.GetVisualDescendants().OfType<StatTile>().ToList();
            Assert.Equal(["Files", "Original size", "Archive size", "Method"], tiles.Select(t => t.Label));
            Assert.Equal("11", tiles[0].Value);
            Assert.Equal("Balanced", tiles[3].Value);
            Audit(d, "details dialog");
            Render.Shoot(d, "dialog-archive-details");
            d.Close();
        }
        p.CloseArchive();
        w.Close();
    });

    [Fact]
    public void ThePageAndItsDialogsAreStrict()
    {
        foreach (var t in new[] { typeof(ArchivesPage), typeof(ExtractDialog), typeof(OperationDialog), typeof(RecoverDialog), typeof(ArchiveDetailsDialog), typeof(ChangedCopiesDialog) })
            Assert.True(LayoutAudit.IsStrict(t), t.Name);
    }

    [Fact]
    public Task TheAutomationTreeNamesEveryPartOfTheBrowser() => Headless.Run(async () =>
    {
        var (p, w) = Page();
        await Settle(p.OpenArchiveAsync(fx.Nested));
        p.EnterFolder(p.Shown!.Tree.Find("docs")!);
        Pump();
        var tree = Render.Automation(p);
        Assert.Contains(tree, a => a.Role == AutomationControlType.Tree && a.Name == "Folders in the archive");
        Assert.Contains(tree, a => a.Role == AutomationControlType.TreeItem && a.Name == "docs");
        Assert.Contains(tree, a => a.Role == AutomationControlType.List && a.Name == "Files in docs");
        Assert.Contains(tree, a => a.Role == AutomationControlType.ListItem && a.Name.StartsWith("readme.txt, 15 bytes", StringComparison.Ordinal));
        Assert.Contains(tree, a => a.Name == "Path in the archive");
        Assert.Contains(tree, a => a.Role == AutomationControlType.Button && a.Name == "Go to nested.osa");
        Assert.Contains(tree, a => a.Role == AutomationControlType.Edit && a.Name == "Search the archive");
        Assert.Contains(tree, a => a.Name == "2 items in this folder");
        Assert.Contains(tree, a => a.Role == AutomationControlType.Button && a.Name == "More actions");
        p.CloseArchive();
        w.Close();
    });

    // ------------------------------------------------------------------ jobs

    [Fact]
    public Task ExtractSelectedRunsAsAJobBelowTheCurrentFolder() => Headless.Run(async () =>
    {
        var (p, w) = Page();
        await Settle(p.OpenArchiveAsync(fx.Nested));
        p.EnterFolder(p.Shown!.Tree.Find("docs/img")!);
        p.FileList.Inner.SelectedItems!.Add(Row(p, "photo1.png"));
        p.FileList.Inner.SelectedItems!.Add(Row(p, "photo10.png"));
        Pump();
        Assert.StartsWith("2 files, 4.7 KB selected", p.SelectionLine);
        string dest = Path.Combine(fx.Root, "extract-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dest);
        JobRequest? seen = null;
        ArchivesPage.ExtractDialogOverride = d => { d.Accept(dest, subfolder: false, replace: false); return true; };
        ArchivesPage.EnqueueOverride = r => { seen = r; return Task.FromResult(Guid.NewGuid()); };
        try { await Settle(p.ExtractAsync(selected: true)); }
        finally
        {
            ArchivesPage.ExtractDialogOverride = null;
            ArchivesPage.EnqueueOverride = null;
        }
        Assert.NotNull(seen);
        Assert.Equal(JobKind.Extract, seen!.Kind);
        Assert.Equal(dest, seen.Output);
        Assert.Equal("docs/img", seen.IncludeBase);
        Assert.Equal(["docs/img/photo1.png", "docs/img/photo10.png"], seen.Include!.Order(StringComparer.Ordinal));
        Assert.Null(seen.Password);
        Assert.False(seen.Overwrite);
        var job = await RunJob(seen);
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(["photo1.png", "photo10.png"], Directory.GetFiles(dest).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(Sha(Path.Combine(fx.Root, "nested-source", "docs", "img", "photo10.png")), Sha(Path.Combine(dest, "photo10.png")));
        var test = await Settle2(p.TestAsync());
        Assert.Equal(JobKind.Test, test!.Kind);
        p.CloseArchive();
        w.Close();
    });

    private static async Task<T> Settle2<T>(Task<T> t)
    {
        await Settle(t);
        return await t;
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static async Task<JobSnapshot> RunJob(JobRequest r)
    {
        var s = new OsmiumSettings();
        s.Performance.Threads = 2;
        using var jm = new JobManager(() => s, () => new RuleSet());
        var done = new TaskCompletionSource<JobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        jm.JobFinished += j => done.TrySetResult(j);
        jm.Enqueue(r);
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
    }

    [Fact]
    public Task TheExtractDialogSaysWhatHappensToReplacedFiles() => Headless.Run(() =>
    {
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark, Tokens.HighContrast })
        {
            var d = new ExtractDialog(fx.Nested, fx.Root, "11 files, 8.9 KB", subfolder: true) { RequestedThemeVariant = theme };
            Render.Show(d);
            Assert.Equal("nested", d.Stem);
            Assert.Equal("Extract", d.Buttons[^1].Content);
            Assert.Contains("primary", d.Buttons[^1].Classes);
            d.Accept(fx.Root, subfolder: true, replace: true);
            Pump();
            Assert.Contains("Recycle Bin", d.ReplaceNote);
            Assert.Equal(Path.Combine(fx.Root, "nested"), d.Output);
            Audit(d, "extract dialog");
            Render.Shoot(d, "dialog-extract");
            d.Close();

            var op = new OperationDialog("Opening · .osa 1.1", "report.txt") { RequestedThemeVariant = theme };
            Render.Show(op);
            op.Freeze(0.35, "1.2 MB of 3.4 MB");
            Pump();
            Assert.Equal("35 %", op.Meter.Spoken);
            Render.Shoot(op, "dialog-operation");
            op.Finish();
        }
    });

    // ------------------------------------------------------------------ open a file

    [Fact]
    public Task OpeningAFileExtractsOnlyThatEntryAndLaunchesItsPath() => Headless.Run(async () =>
    {
        var (p, w) = Page();
        await Settle(p.OpenArchiveAsync(fx.Nested));
        var launched = new List<string>();
        var asked = new List<string>();
        ShellLaunch.Override = launched.Add;
        var before = Ui.Unattended;
        Ui.Unattended = asked.Add;
        try
        {
            await Settle(p.OpenFileAsync(Row(p, "report.txt")));
            string path = Assert.Single(launched);
            Assert.True(PathContainment.IsInside(Path.Combine(fx.Root, "tmp"), path));
            Assert.Equal("The quarterly report.\n", File.ReadAllText(path));
            Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!));
            // A program: asked first (answered no unattended), nothing launched.
            await Settle(p.OpenFileAsync(Row(p, "setup.exe")));
            Assert.Single(launched);
            Assert.Contains(asked, a => a.StartsWith("'setup.exe' from nested.osa is a program or a file that can run code.", StringComparison.Ordinal));
            // A changed copy gets its banner.
            File.AppendAllText(path, "edited");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
            p.CheckChangedCopies();
            // Copies changed in other tests of this process may be counted too.
            Assert.Contains(p.BannerList, b => System.Text.RegularExpressions.Regex.IsMatch(b.Text!, @"^\d+ files? you opened (was|were) changed\. Archives are read-only here\.") && b.ActionText == "Show…");
            Assert.Contains(p.ChangedShown, c => c.Name == "report.txt");
            // Saved copies need no banner until they change again.
            string saved = Path.Combine(fx.Root, "saved-" + Guid.NewGuid().ToString("N")[..6]);
            await Settle(p.SaveCopiesAsync(p.ChangedShown, saved));
            Assert.Contains("report.txt", Directory.GetFiles(saved).Select(Path.GetFileName));
            Assert.DoesNotContain(p.ChangedShown, c => c.Name == "report.txt");
        }
        finally
        {
            ShellLaunch.Override = null;
            Ui.Unattended = before;
        }
        p.CloseArchive();
        w.Close();
    });

    [Fact]
    public Task AnEncryptedArchiveShowsItsTagAndCopiesSayTheyAreNotEncrypted() => Headless.Run(async () =>
    {
        string src = Path.Combine(fx.Root, "secret-src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "secret.txt"), "the secret");
        string archive = Path.Combine(fx.Root, "secret.osa");
        if (!File.Exists(archive))
            await Task.Run(async () =>
            {
                var scan = Scanner.Scan([Path.Combine(src, "secret.txt")], null, Ct);
                var plan = await new Planner(new PlanOptions { Profile = Profile.ByName("store"), MemoryBudget = 1L << 30, Threads = 2 }).BuildAsync(scan, Ct);
                await ArchiveBuilder.BuildAsync(plan, new BuildOptions
                {
                    OutputPath = archive, Password = "pw", Kdf = Osmium.Core.Crypto.KdfPresets.Floor, MemoryBudget = 1L << 30, Threads = 2,
                }, Ct);
            });
        ArchivesPage.PasswordOverride = _ => "pw";
        var launched = new List<string>();
        var told = new List<string>();
        ShellLaunch.Override = launched.Add;
        var before = Ui.Unattended;
        Ui.Unattended = told.Add;
        try
        {
            foreach (var theme in new[] { ThemeVariant.Light, Tokens.HighContrast })
            {
                var (p, w) = Page(theme);
                await Settle(p.OpenArchiveAsync(archive));
                Assert.NotNull(p.Shown);
                Assert.Contains(p.Tags.Children.OfType<Tag>(), t => t.Text == "Encrypted");
                if (theme == ThemeVariant.Light)
                {
                    ArchiveTemp.EncryptedNoticeShown = false;
                    await Settle(p.OpenFileAsync(Row(p, "secret.txt")));
                    string path = launched[^1];
                    Assert.Contains(told, t => t.StartsWith("Files you open from an encrypted archive are decrypted into", StringComparison.Ordinal));
                    File.AppendAllText(path, " edited");
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(3));
                    p.CheckChangedCopies();
                    Assert.Contains(p.ChangedShown, c => c.Name == "secret.txt" && c.Encrypted);
                    Assert.Contains(p.BannerList, b => b.Text!.EndsWith("came from encrypted archives and is not encrypted.", StringComparison.Ordinal)
                        || b.Text.EndsWith("This copy came from an encrypted archive and is not encrypted.", StringComparison.Ordinal)
                        || b.Text.EndsWith("These copies came from encrypted archives and are not encrypted.", StringComparison.Ordinal));
                    var dialog = new ChangedCopiesDialog(p.ChangedShown, () => Task.CompletedTask);
                    Render.Show(dialog);
                    Audit(dialog, "changed copies dialog");
                    Render.Shoot(dialog, "dialog-changed-copies");
                    dialog.Close();
                }
                Render.Shoot(w, "page-archives-encrypted");
                p.CloseArchive();
                w.Close();
            }
        }
        finally
        {
            ArchivesPage.PasswordOverride = null;
            ShellLaunch.Override = null;
            Ui.Unattended = before;
        }
    });

    // ------------------------------------------------------------------ drag and copy

    [Fact]
    public Task AReadyLineIsNotShownForASelectionChangedWhilePreparing() => Headless.Run(async () =>
    {
        var (p, w) = Page();
        await Settle(p.OpenArchiveAsync(fx.Nested));
        p.EnterFolder(p.Shown!.Tree.Find("docs/img")!);
        p.FileList.Inner.SelectedItems!.Add(Row(p, "photo1.png"));
        p.FileList.Inner.SelectedItems!.Add(Row(p, "photo2.png"));
        Pump();
        try
        {
            var drag = p.DragAsync(null); // no button held: the line says the files are ready
            p.FileList.Inner.SelectedItems!.Remove(Row(p, "photo2.png"));
            await Settle(drag);
            Pump();
            Assert.DoesNotContain("Ready", p.SelectionLine, StringComparison.Ordinal);
            Assert.StartsWith("1 file", p.SelectionLine, StringComparison.Ordinal);
            // The selection it was made for gets it.
            await Settle(p.DragAsync(null));
            Assert.StartsWith("Ready: 1 file", p.SelectionLine, StringComparison.Ordinal);
        }
        finally { p.CloseArchive(); w.Close(); }
    });

    [Fact]
    public Task DragAndCopyHandOutThePreparedFiles() => Headless.Run(async () =>
    {
        var (p, w) = Page();
        await Settle(p.OpenArchiveAsync(fx.Nested));
        p.EnterFolder(p.Shown!.Tree.Find("docs/img")!);
        p.FileList.Inner.SelectedItems!.Add(Row(p, "photo1.png"));
        p.FileList.Inner.SelectedItems!.Add(Row(p, "photo2.png"));
        Pump();
        IReadOnlyList<string>? dragged = null, copied = null;
        ArchivesPage.DragOverride = x => dragged = x;
        ArchivesPage.ClipboardOverride = x => copied = x;
        try
        {
            await Settle(p.DragAsync(null));
            Assert.NotNull(dragged);
            Assert.Equal(["photo1.png", "photo2.png"], dragged!.Select(Path.GetFileName).Order(StringComparer.Ordinal));
            Assert.All(dragged!, d => Assert.True(File.Exists(d)));
            await Settle(p.CopyFilesAsync());
            Assert.Equal(dragged, copied); // the same prepared files, not extracted again
            Assert.Equal("Copied 2 files. They can be pasted until Osmium exits.", p.SelectionLine);
            // Another selection gets its own line back; so does the folder after a close and a reopen.
            p.FileList.Inner.SelectedItems!.Remove(Row(p, "photo2.png"));
            Pump();
            Assert.StartsWith("1 file", p.SelectionLine, StringComparison.Ordinal);
            Assert.DoesNotContain("Copied", p.SelectionLine, StringComparison.Ordinal);
            p.FileList.Inner.SelectedItems!.Add(Row(p, "photo2.png"));
            await Settle(p.CopyFilesAsync());
            p.CloseArchive();
            await Settle(p.OpenArchiveAsync(fx.Nested));
            p.EnterFolder(p.Shown!.Tree.Find("docs")!);
            Pump();
            Assert.Equal("2 items in this folder", p.SelectionLine);
            p.EnterFolder(p.Shown!.Tree.Find("docs/img")!);
            p.FileList.Inner.SelectedItems!.Add(Row(p, "photo1.png"));
            p.FileList.Inner.SelectedItems!.Add(Row(p, "photo2.png"));
            Pump();
            // Over the limit: a banner, no drag.
            ArchivesPage.Limits = (1, 1L << 20);
            dragged = null;
            await Settle(p.DragAsync(null));
            Assert.Null(dragged);
            Assert.Contains(p.BannerList, b => b.Text == "Large selections: use Extract selected." && b.ActionText == "Extract selected…");
        }
        finally
        {
            ArchivesPage.DragOverride = null;
            ArchivesPage.ClipboardOverride = null;
            ArchivesPage.Limits = (DragLimits.MaxFiles, DragLimits.MaxBytes);
        }
        p.CloseArchive();
        w.Close();
    });

    // ------------------------------------------------------------------ damage and recovery

    [Fact]
    public Task ADamagedOsaOffersRecoverFiles() => Headless.Run(async () =>
    {
        string damaged = Path.Combine(fx.Root, "damaged.osa");
        File.Copy(fx.Nested, damaged, overwrite: true);
        using (var fs = new FileStream(damaged, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Seek(-8, SeekOrigin.End);
            fs.Write(new byte[8]);
        }
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var (p, w) = Page(theme);
            await Settle(p.OpenArchiveAsync(damaged));
            if (p.Shown is not null)
            {
                // The spare copy carried the open: a warning banner instead of an error.
                Assert.NotEmpty(p.BannerList);
                Render.Shoot(w, "page-archives-spare-used");
            }
            else
            {
                // Changed copies from other tests may have banners of their own (the temporary session is the process's).
                var banner = Assert.Single(p.BannerList, b => b.Kind == BannerKind.Error);
                Assert.Equal("Recover files…", banner.ActionText);
                Render.Shoot(w, "page-archives-damaged");
            }
            string dest = Path.Combine(fx.Root, "recovered-" + theme);
            ArchivesPage.RecoverDestinationOverride = _ => dest;
            try { await Settle(p.RecoverAsync(damaged)); }
            finally { ArchivesPage.RecoverDestinationOverride = null; }
            var r = p.LastRecovery!;
            Assert.Equal(11, r.FilesTotal);
            Assert.Equal(11, r.FilesRecovered);
            var dialog = new RecoverDialog(r) { RequestedThemeVariant = theme };
            Render.Show(dialog);
            Audit(dialog, "recover dialog");
            Render.Shoot(dialog, "dialog-recover-result");
            Assert.Equal("Close", dialog.Buttons[^1].Content);
            dialog.Close();
            p.CloseArchive();
            w.Close();
        }
    });

    [Fact]
    public Task RecoverIsRefusedForOtherFormats() => Headless.Run(async () =>
    {
        string zip = Path.Combine(fx.Root, "plain.zip");
        if (!File.Exists(zip))
        {
            string src = Path.Combine(fx.Root, "zipsrc");
            Directory.CreateDirectory(Path.Combine(src, "folder"));
            File.WriteAllText(Path.Combine(src, "folder", "a.txt"), "aaa");
            File.WriteAllText(Path.Combine(src, "b.txt"), "bbbb");
            System.IO.Compression.ZipFile.CreateFromDirectory(src, zip);
        }
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var (p, w) = Page(theme);
            await Settle(p.OpenArchiveAsync(zip));
            Assert.NotNull(p.Shown);
            Assert.Equal(ArchiveKind.Zip, p.Shown!.Kind);
            Assert.Equal(["folder", "b.txt"], Names(p));
            Assert.Equal("7 bytes", Amounts.Size(p.Shown.Tree.Root.TotalSize!.Value));
            Assert.Contains(p.FileList.Columns, c => c.Header == "Packed");
            Render.Shoot(w, "page-archives-zip");
            await Settle(p.RecoverAsync(zip));
            Assert.Contains(p.BannerList, b => b.Text == "Recovery works for .osa archives only.");
            p.CloseArchive();
            w.Close();
        }
    });

    // ------------------------------------------------------------------ scale

    [Fact]
    public Task AHundredThousandEntriesInAThousandFolders() => Headless.Run(async () =>
    {
        string path = ArchiveSamples.Spread(Path.Combine(fx.Root, "spread.osa"));
        var (p, w) = Page();
        var clock = Stopwatch.StartNew();
        await Settle(p.OpenArchiveAsync(path));
        output.WriteLine($"spread: open {clock.ElapsedMilliseconds} ms (load {LoadAverage()})");
        Assert.Equal(1000, p.Shown!.Tree.FolderTotal);
        clock.Restart();
        p.EnterFolder(p.Shown.Tree.Find("d0420")!);
        Pump();
        output.WriteLine($"spread: folder switch {clock.ElapsedMilliseconds} ms");
        Assert.Equal(100, p.FileList.Rows.Count);
        p.FileList.SelectAll();
        Pump();
        Assert.StartsWith("100 files", p.SelectionLine);
        p.FileList.SortBy(p.FileList.Columns.First(c => c.Header == "Size"), descending: false);
        clock.Restart();
        await Settle(p.SearchNowAsync("file099999"));
        output.WriteLine($"spread: search {clock.ElapsedMilliseconds} ms");
        Assert.Single(p.FileList.Rows);
        p.SearchBox.Text = "";
        clock.Restart();
        var root = p.FolderTree.VisibleNodes[0];
        foreach (var n in root.Children.Take(50).ToList()) p.FolderTree.Expand(n);
        Pump();
        output.WriteLine($"spread: 50 tree expansions {clock.ElapsedMilliseconds} ms");
        Assert.InRange(RealizedRows(p), 1, 80);
        Assert.InRange(RealizedTreeItems(p), 1, 80);
        p.CloseArchive();
        w.Close();
    });

    [Fact]
    public Task AHundredThousandEntriesInOneFolder() => Headless.Run(async () =>
    {
        string path = ArchiveSamples.Flat(Path.Combine(fx.Root, "flat.osa"));
        var (p, w) = Page();
        var clock = Stopwatch.StartNew();
        await Settle(p.OpenArchiveAsync(path));
        output.WriteLine($"flat: open {clock.ElapsedMilliseconds} ms (load {LoadAverage()})");
        clock.Restart();
        p.EnterFolder(p.Shown!.Tree.Find("all")!);
        Pump();
        output.WriteLine($"flat: enter the 100,000-file folder {clock.ElapsedMilliseconds} ms");
        Assert.Equal(100_000, p.FileList.Rows.Count);
        Assert.InRange(RealizedRows(p), 1, 80);
        clock.Restart();
        p.FileList.Inner.ScrollIntoView(p.FileList.Rows.Count - 1);
        Pump();
        output.WriteLine($"flat: scroll to the end {clock.ElapsedMilliseconds} ms");
        Assert.InRange(RealizedRows(p), 1, 80);
        var name = p.FileList.Columns.First(c => c.Header == "Name");
        clock.Restart();
        p.FileList.SortBy(name, descending: false);
        output.WriteLine($"flat: sort by name {clock.ElapsedMilliseconds} ms");
        Assert.Equal("file0.txt", ((ArchiveRow)p.FileList.Rows[0]).Name);
        Assert.Equal("file1.txt", ((ArchiveRow)p.FileList.Rows[1]).Name);
        Assert.Equal("file2.txt", ((ArchiveRow)p.FileList.Rows[2]).Name);
        Assert.Equal("file99999.txt", ((ArchiveRow)p.FileList.Rows[^1]).Name);
        clock.Restart();
        p.FileList.SortBy(p.FileList.Columns.First(c => c.Header == "Size"), descending: false);
        output.WriteLine($"flat: sort by size {clock.ElapsedMilliseconds} ms");
        Assert.Equal("file0.txt", ((ArchiveRow)p.FileList.Rows[0]).Name); // equal sizes keep the name order
        p.FileList.SelectAll();
        Pump();
        IReadOnlyList<string>? copied = null;
        ArchivesPage.ClipboardOverride = x => copied = x;
        try { await Settle(p.CopyFilesAsync()); }
        finally { ArchivesPage.ClipboardOverride = null; }
        Assert.Null(copied);
        Assert.Contains(p.BannerList, b => b.Text == "Large selections: use Extract selected.");
        var names = Render.Automation(p.FileList).Select(a => a.Name).ToList();
        Assert.Contains(names, n => n.StartsWith("file", StringComparison.Ordinal));
        Assert.InRange(RealizedRows(p), 1, 80);
        p.CloseArchive();
        w.Close();
    });

    [Fact]
    public Task ASearchThatHitsTheCap() => Headless.Run(async () =>
    {
        string path = Path.Combine(fx.Root, "flat.osa");
        if (!File.Exists(path)) ArchiveSamples.Flat(path);
        var (p, w) = Page();
        await Settle(p.OpenArchiveAsync(path));
        var clock = Stopwatch.StartNew();
        await Settle(p.SearchNowAsync("*.txt"));
        output.WriteLine($"cap: search {clock.ElapsedMilliseconds} ms (load {LoadAverage()})");
        Assert.Equal(ItemFilter.MaxShown, p.FileList.Rows.Count);
        Assert.Equal(90_000, p.SearchResults!.More);
        Assert.StartsWith("10,000 matches shown, and 90,000 more.", p.SelectionLine);
        p.FileList.Inner.ScrollIntoView(p.FileList.Rows.Count - 1);
        Pump();
        Assert.InRange(RealizedRows(p), 1, 80);
        p.SearchBox.Text = "";
        p.SearchBox.Focus();
        w.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Settle(p.SearchNowAsync(""));
        Assert.Null(p.SearchResults);
        Assert.Equal("all", Assert.Single(Names(p)));
        p.CloseArchive();
        w.Close();
    });

    [Fact]
    public Task AWideAndDeepTree() => Headless.Run(async () =>
    {
        string path = ArchiveSamples.WideAndDeep(Path.Combine(fx.Root, "wide.osa"));
        var (p, w) = Page();
        await Settle(p.OpenArchiveAsync(path));
        var wide = p.Shown!.Tree.Find("wide")!;
        var clock = Stopwatch.StartNew();
        p.EnterFolder(wide);
        Pump();
        var node = p.FolderTree.SelectedNode!;
        p.FolderTree.Expand(node);
        Pump();
        output.WriteLine($"wide: expand 10,000 folders {clock.ElapsedMilliseconds} ms (load {LoadAverage()})");
        p.FolderTree.SelectedNode = p.FolderTree.VisibleNodes[^2];
        Pump();
        Assert.InRange(RealizedTreeItems(p), 1, 80);
        Assert.Equal(10_000, wide.Folders.Count);
        // The chain: Right arrow from the root of the chain down to its leaf.
        var level0 = p.Shown.Tree.Find("level0")!;
        p.EnterFolder(level0);
        Pump();
        p.FolderTree.Inner.Focus();
        clock.Restart();
        for (int i = 0; i < 2 * 60; i++)
            p.FolderTree.Inner.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right, Source = p.FolderTree.Inner });
        Pump();
        output.WriteLine($"deep: 120 Right arrows {clock.ElapsedMilliseconds} ms");
        Assert.Equal("level59", ((ArchiveFolder)p.FolderTree.SelectedNode!.Value!).Name);
        Assert.Equal(59, p.CurrentFolder!.Depth - 1);
        Assert.InRange(RealizedTreeItems(p), 1, 80);
        Assert.True(p.PathBarControl.Folded);
        Assert.Contains("More folders", p.PathBarControl.Shown);
        Assert.Equal("Go to level59", p.PathBarControl.Shown[^1]);
        p.CloseArchive();
        w.Close();
    });

    private static string LoadAverage() =>
        File.Exists("/proc/loadavg") ? string.Join(' ', File.ReadAllText("/proc/loadavg").Split(' ').Take(3)) : "unknown";
}
