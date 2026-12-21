using System.Security.Cryptography;
using Osmium.Desktop.Archives;
using Osmium.Desktop.Jobs;
using Osmium.Ui.Archives;
using Osmium.Ui.Pages;
using Osmium.Ui.Shell;

namespace Osmium.Ui.SelfTest;

internal static partial class SelfTest
{
    /// <summary>The Archives page's steps and screenshots. Leaves the main window at its size on the Compress page with the
    /// nested archive open on the Archives page, inside the docs folder.</summary>
    static partial void ArchiveSteps(SelfTestContext ctx)
    {
        var main = ctx.HostMain();
        main.Navigate(PageNames.Archives);
        var page = main.ArchivesPage;
        ctx.Pump();

        ctx.Step("Archives page", () =>
        {
            if (ctx.JobArchive is not { } job)
            {
                ctx.Note("page-archives: the job archive comes from the Compress steps, which made none in this run");
                return;
            }
            ctx.Await(page.OpenArchiveAsync(job));
            if (page.Shown is null) throw new InvalidOperationException("The job archive did not open.");
            ctx.Shoot(main, "page-archives", "The Archives page with an archive open: its summary, folders and files.");
        });

        string? nested = null;
        ctx.Step("Archives page: nested archive", () =>
        {
            var build = Task.Run(() => ArchiveSamples.NestedAsync(ctx.TempDir, CancellationToken.None));
            ctx.Await(build, JobTimeout);
            nested = build.Result;
            ctx.Await(page.OpenArchiveAsync(nested));
            var docs = page.Shown?.Tree.Find("docs") ?? throw new InvalidOperationException("No docs folder.");
            page.EnterFolder(docs);
            ctx.Pump();
            var names = page.FileList.Rows.Cast<ArchiveRow>().Select(r => r.Name).ToList();
            if (!names.SequenceEqual(["img", "readme.txt"])) throw new InvalidOperationException("docs shows " + string.Join(", ", names));
            ctx.Shoot(main, "page-archives-folder", "Browsing a folder of an archive, with the folder tree and the path bar.");
        });
        if (nested is null) { ctx.RestoreMain(); return; }

        ctx.Step("Archives page: search", () =>
        {
            ctx.Await(page.SearchNowAsync("file1"));
            ctx.Pump();
            var row = page.FileList.Rows.Cast<ArchiveRow>().SingleOrDefault() ?? throw new InvalidOperationException("Search found no single result.");
            if (row.Name != "file10.txt" || row.Parent.Path != "") throw new InvalidOperationException("Search found " + row.Name);
            ctx.Shoot(main, "page-archives-search", "Searching every name in an archive.");
            page.SearchBox.Text = "";
            ctx.Await(page.SearchNowAsync(""));
        });

        ctx.Step("Archives page: sort", () =>
        {
            page.EnterFolder(page.Shown!.Tree.Root);
            var name = page.FileList.Columns.First(c => c.Header == "Name");
            page.FileList.SortBy(name, descending: false);
            var names = page.FileList.Rows.Cast<ArchiveRow>().Select(r => r.Name).ToList();
            if (names.IndexOf("file2.txt") > names.IndexOf("file10.txt")) throw new InvalidOperationException("file10.txt sorts before file2.txt");
            page.FileList.SortBy(page.FileList.Columns.First(c => c.Header == "Size"), descending: false);
            page.FileList.SortBy(name, descending: false);
        });

        ctx.Step("Archives page: extract selected", () =>
        {
            page.EnterFolder(page.Shown!.Tree.Find("docs/img")!);
            ctx.Pump();
            foreach (var r in page.FileList.Rows.Cast<ArchiveRow>().Where(r => r.Name is "photo1.png" or "photo10.png").ToList())
                page.FileList.Inner.SelectedItems!.Add(r);
            string dest = Path.Combine(ctx.TempDir, "extract-selected");
            Directory.CreateDirectory(dest);
            ArchivesPage.ExtractDialogOverride = d => { d.Accept(dest, subfolder: false, replace: false); return true; };
            try { ctx.Await(page.ExtractAsync(selected: true)); }
            finally { ArchivesPage.ExtractDialogOverride = null; }
            ctx.WaitFor(() => Directory.GetFiles(dest).Length >= 2 && ctx.Host.Jobs.Snapshots.All(j => !j.IsActive), JobTimeout);
            var got = Directory.GetFiles(dest).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
            if (!got.SequenceEqual(["photo1.png", "photo10.png"])) throw new InvalidOperationException("Extracted " + string.Join(", ", got));
            string source = Path.Combine(ctx.TempDir, "nested-source", "docs", "img", "photo10.png");
            if (Sha(source) != Sha(Path.Combine(dest, "photo10.png"))) throw new InvalidOperationException("photo10.png differs");
            main.Navigate(PageNames.Archives);
        });

        ctx.Step("Archives page: open a file", () =>
        {
            var launched = new List<string>();
            var asked = new List<string>();
            var unattended = Ui.Unattended;
            ShellLaunch.Override = launched.Add;
            Ui.Unattended = asked.Add; // the program question is expected here, and answered No
            try
            {
                page.EnterFolder(page.Shown!.Tree.Root);
                ctx.Await(page.OpenFileAsync(page.FileList.Rows.Cast<ArchiveRow>().First(r => r.Name == "report.txt")));
                string path = launched.SingleOrDefault() ?? throw new InvalidOperationException("Nothing was launched.");
                if (!PathContainment.IsInside(TempSession.DefaultRoot, path)) throw new InvalidOperationException("The opened file is outside the temporary folder.");
                if (File.ReadAllText(path) != "The quarterly report.\n") throw new InvalidOperationException("The opened file's content differs.");
                if (Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!).Count() != 1) throw new InvalidOperationException("Other files were written.");
                ctx.Await(page.OpenFileAsync(page.FileList.Rows.Cast<ArchiveRow>().First(r => r.Name == "setup.exe")));
                if (launched.Count != 1) throw new InvalidOperationException("setup.exe was launched after No.");
                if (!asked.Any(q => q.Contains("setup.exe", StringComparison.Ordinal))) throw new InvalidOperationException("setup.exe was opened without a question.");
                if (asked.Count != 1) throw new InvalidOperationException("Unexpected messages: " + string.Join(" | ", asked));
            }
            finally
            {
                ShellLaunch.Override = null;
                Ui.Unattended = unattended;
            }
        });

        ctx.Step("Archives page: drag and copy", () =>
        {
            page.EnterFolder(page.Shown!.Tree.Find("docs/img")!);
            ctx.Pump();
            foreach (var r in page.FileList.Rows.Cast<ArchiveRow>().Where(r => r.Name is "photo1.png" or "photo2.png").ToList())
                page.FileList.Inner.SelectedItems!.Add(r);
            IReadOnlyList<string>? dragged = null, copied = null;
            ArchivesPage.DragOverride = x => dragged = x;
            ArchivesPage.ClipboardOverride = x => copied = x;
            try
            {
                ctx.Await(page.DragAsync(null));
                ctx.Await(page.CopyFilesAsync());
                if (dragged is null || dragged.Count != 2 || copied is null || !copied.SequenceEqual(dragged))
                    throw new InvalidOperationException("The drag and the copy did not hand out the two prepared files.");
                ArchivesPage.Limits = (1, 1L << 20);
                dragged = null;
                ctx.Await(page.DragAsync(null));
                if (dragged is not null) throw new InvalidOperationException("A selection over the limit was dragged.");
            }
            finally
            {
                ArchivesPage.DragOverride = null;
                ArchivesPage.ClipboardOverride = null;
                ArchivesPage.Limits = (DragLimits.MaxFiles, DragLimits.MaxBytes);
            }
        });

        ctx.Step("Archives page: ZIP", () =>
        {
            string src = Path.Combine(ctx.TempDir, "zip-source");
            Directory.CreateDirectory(Path.Combine(src, "folder"));
            File.WriteAllText(Path.Combine(src, "folder", "a.txt"), "aaa");
            File.WriteAllText(Path.Combine(src, "b.txt"), "bbbb");
            string zip = Path.Combine(ctx.TempDir, "plain.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(src, zip);
            ctx.Await(page.OpenArchiveAsync(zip));
            if (page.Shown is null || page.Shown.Tree.Root.TotalSize != 7) throw new InvalidOperationException("The ZIP did not open with its sizes.");
            ctx.Shoot(main, "page-archives-zip", "A ZIP archive on the Archives page.");
        });

        ctx.Step("Archives page: damaged .osa", () =>
        {
            string damaged = Path.Combine(ctx.TempDir, "damaged.osa");
            File.Copy(nested, damaged, overwrite: true);
            using (var fs = new FileStream(damaged, FileMode.Open, FileAccess.ReadWrite))
            {
                fs.Seek(-8, SeekOrigin.End);
                fs.Write(new byte[8]);
            }
            ctx.Await(page.OpenArchiveAsync(damaged));
            string dest = Path.Combine(ctx.TempDir, "recovered");
            ArchivesPage.RecoverDestinationOverride = _ => dest;
            try { ctx.Await(page.RecoverAsync(damaged), JobTimeout); }
            finally { ArchivesPage.RecoverDestinationOverride = null; }
            var r = page.LastRecovery ?? throw new InvalidOperationException("Recover files gave no result.");
            if (r.FilesRecovered != r.FilesTotal) throw new InvalidOperationException($"Recovered {r.FilesRecovered} of {r.FilesTotal}.");
            var dialog = new RecoverDialog(r);
            dialog.Show();
            ctx.Pump();
            ctx.Shoot(dialog, "dialog-recover-result", "What Recover files found in a damaged archive.");
            dialog.Close();
        });

        ctx.Step("Archives page: 100,000 entries", () =>
        {
            string path = ArchiveSamples.Spread(Path.Combine(ctx.TempDir, "spread.osa"));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            ctx.Await(page.OpenArchiveAsync(path));
            ctx.Note($"100,000 entries: open {clock.ElapsedMilliseconds} ms");
            clock.Restart();
            page.EnterFolder(page.Shown!.Tree.Find("d0420")!);
            ctx.Pump();
            ctx.Note($"100,000 entries: folder switch {clock.ElapsedMilliseconds} ms");
            if (page.FileList.Rows.Count != 100 || page.Shown.Tree.FolderTotal != 1000) throw new InvalidOperationException("Wrong folder contents.");
        });

        ctx.Step("Archives page: empty", () =>
        {
            page.CloseArchive();
            ctx.Pump();
            ctx.Shoot(main, "page-archives-empty", "The Archives page with nothing open.");
            ctx.Await(page.OpenArchiveAsync(nested));
            page.EnterFolder(page.Shown!.Tree.Find("docs")!);
        });

        ctx.Step("Archives page: dialogs", () =>
        {
            var extract = new ExtractDialog(nested, ctx.TempDir, "11 files", subfolder: true);
            extract.Show();
            ctx.Pump();
            ctx.Shoot(extract, "dialog-extract", "The Extract dialog.");
            extract.Close();
            var op = new OperationDialog("Opening · .osa", "report.txt");
            op.Show();
            op.Freeze(0.35, "1.2 MB of 3.4 MB");
            ctx.Pump();
            ctx.Shoot(op, "dialog-operation", "Opening a file from an archive.");
            op.Finish();
        });

        ctx.Skip("Archives page: Mark of the Web", "the zone check of opened files is added with the shell icons");
        ctx.Skip("Archives page: copied files outlive the window process", "the exit cleanup is not on main yet");
        ctx.RestoreMain();
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
