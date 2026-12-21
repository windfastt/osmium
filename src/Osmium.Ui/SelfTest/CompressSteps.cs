using Avalonia.Controls;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Samples;
using Osmium.Desktop.Tray;
using Osmium.Ui.Controls;
using Osmium.Ui.Pages;
using Osmium.Ui.Passwords;
using Osmium.Ui.Shell;

namespace Osmium.Ui.SelfTest;

internal static partial class SelfTest
{
    /// <summary>The Compress page's steps and screenshots, and the password dialog's. They make the sample folder and
    /// the compression job the later steps use, and leave the main window on the Compress page with the sample files
    /// added and .osa chosen.</summary>
    static partial void CompressSteps(SelfTestContext ctx)
    {
        ctx.Step("sample folder", () =>
        {
            string folder = Path.Combine(ctx.TempDir, "Osmium sample");
            Directory.CreateDirectory(folder);
            ctx.SampleFiles = [.. SampleFiles.Write(folder).Order(StringComparer.Ordinal)];
            ctx.SampleFolder = folder;
        });

        var main = ctx.HostMain();
        var page = main.CompressPage;
        ctx.Step("main window", () =>
        {
            ctx.Pump();
            ctx.Shoot(main, "page-compress", "Compress page before any files are added");
            Audit(ctx, main, "Compress page, empty");
        });
        if (ctx.SampleFiles.Count == 0) { ctx.Skip("Compress page", "no sample files"); return; }

        ctx.Step("Compress page: Analyze", () =>
        {
            page.AddPaths(ctx.SampleFiles);
            page.SelectProfile("max");
            ctx.Await(page.AnalyzeAsync());
            ctx.Pump();
            ctx.Shoot(main, "page-compress-filled",
                $"Compress page: the {ctx.SampleFiles.Count} sample files after Analyze, with their detected types and the plan of profile max");
            Audit(ctx, main, "Compress page, filled");
        });

        ctx.Step("compression job, profile max", () =>
        {
            var start = page.StartCompressionAsync();
            ctx.Await(start);
            var id = start.Result ?? throw new InvalidOperationException("the Compress button started no job");
            var job = WaitForJob(ctx, id);
            if (job.State != JobState.Completed) throw new InvalidOperationException($"the job ended {job.State}: {job.Error}");
            ctx.JobId = id;
            ctx.JobArchive = job.Output;
            ctx.RestoreMain();
        });

        ctx.Step("Compress page: ZIP", () =>
        {
            // A folder of its own holding exactly the sample files: the first job's .osa sits beside them in the sample
            // folder, and the page still lists the files that job compressed.
            string folder = Path.Combine(ctx.TempDir, "ZIP sample");
            Directory.CreateDirectory(folder);
            foreach (var f in ctx.SampleFiles) File.Copy(f, Path.Combine(folder, Path.GetFileName(f)), overwrite: true);
            page.Clear();
            page.SelectFormat(zip: true);
            try
            {
                page.AddPaths([folder]);
                ctx.Pump();
                ctx.Shoot(main, "page-compress-zip", "Compress page with ZIP file chosen: what does not apply to ZIP files is off, and the line says why");
                Audit(ctx, main, "Compress page, ZIP");
                var start = page.StartCompressionAsync();
                ctx.Await(start);
                var job = WaitForJob(ctx, start.Result ?? throw new InvalidOperationException("the Compress button started no ZIP job"));
                if (job.State != JobState.Completed || job.LeftOut != 0) throw new InvalidOperationException($"the ZIP job ended {job.State}, {job.LeftOut} left out: {job.Error}");
                using var zip = System.IO.Compression.ZipFile.OpenRead(job.Output!);
                var held = zip.Entries.Where(e => e.Name.Length > 0).Select(e => e.Name).Order(StringComparer.Ordinal).ToList();
                var want = ctx.SampleFiles.Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToList();
                if (!held.SequenceEqual(want))
                    throw new InvalidOperationException($"the ZIP file holds {string.Join(", ", held)} instead of the sample files {string.Join(", ", want)}");
            }
            finally
            {
                page.SelectFormat(zip: false);
                page.Clear();
                ctx.RestoreMain();
            }
        });

        ctx.Step("Jobs: left out", () =>
        {
            string folder = Path.Combine(ctx.TempDir, "with a link");
            Directory.CreateDirectory(folder);
            File.Copy(ctx.SampleFiles[0], Path.Combine(folder, Path.GetFileName(ctx.SampleFiles[0])));
            try { File.CreateSymbolicLink(Path.Combine(folder, "link.txt"), ctx.SampleFiles[0]); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ctx.Note("symbolic links cannot be made here: " + e.Message); return; }
            page.Clear();
            page.SelectFormat(zip: false);
            try
            {
                page.AddPaths([folder]);
                page.SelectProfile("fast");
                var start = page.StartCompressionAsync();
                ctx.Await(start);
                var job = WaitForJob(ctx, start.Result ?? throw new InvalidOperationException("no job for the folder with a link"));
                if (job.LeftOut != 1 || TrayText.FinishedStatus(job) != "Completed — 1 file left out")
                    throw new InvalidOperationException($"expected one file left out, got {job.LeftOut}: {TrayText.FinishedStatus(job)}");
            }
            finally
            {
                page.Clear();
                ctx.RestoreMain();
            }
        });

        ctx.Step("Compress page: empty", () =>
        {
            var empty = new CompressPage(ctx.Host);
            var w = new Window { Width = MainClient.Width, Height = MainClient.Height, Content = empty };
            w.Show();
            ctx.Pump();
            ctx.Shoot(w, "page-compress-empty", "Compress page with nothing added: it invites a drop");
            w.Close();
        });

        Dialog(ctx, "dialog-password", "Password dialog for a new archive, before anything is typed",
            () => new PasswordDialog("Password for the new archive", confirm: true), _ => { });
        Dialog(ctx, "dialog-password-new", "Password dialog for a new archive: what the encryption does, and the strength of the password in words",
            () => new PasswordDialog("Password for photos.osa", confirm: true), d =>
            {
                d.PasswordBox.Text = "granite otter velvet quay";
                d.ConfirmBox!.Text = "granite otter velvet quay";
            });
        Dialog(ctx, "dialog-password-caps", "Password dialog while Caps Lock is on",
            () => new PasswordDialog("Password for photos.osa", confirm: true), d =>
            {
                CapsLock.Override = true;
                d.PasswordBox.Text = "sunset";
                d.PasswordBox.Focus();
                d.UpdateCaps();
            });
        CapsLock.Override = null;
        Dialog(ctx, "dialog-password-retry", "Password dialog after a wrong password",
            () => new PasswordDialog("Password for photos.zip", confirm: false, retry: true), _ => { });

        // As the frozen steps expect: the Compress page with the sample files and .osa chosen.
        page.SelectFormat(zip: false);
        page.AddPaths(ctx.SampleFiles);
        ctx.RestoreMain();
    }

    private static JobSnapshot WaitForJob(SelfTestContext ctx, Guid id)
    {
        ctx.WaitFor(() => ctx.App.Jobs.Snapshots.FirstOrDefault(j => j.Id == id) is { IsActive: false }, JobTimeout);
        return ctx.App.Jobs.Snapshots.First(j => j.Id == id);
    }

    private static void Dialog(SelfTestContext ctx, string id, string caption, Func<PasswordDialog> make, Action<PasswordDialog> fill)
    {
        ctx.Step(id, () =>
        {
            var d = make();
            d.Show();
            fill(d);
            ctx.Pump();
            ctx.Shoot(d, id, caption);
            Audit(ctx, d, id);
            d.Close();
        });
    }

    /// <summary>The layout audit's findings: failures for a page or dialog marked strict.</summary>
    private static void Audit(SelfTestContext ctx, Control root, string what)
    {
        var findings = LayoutAudit.Run(root).Where(f => !f.Contains("ViewboxContainer", StringComparison.Ordinal)).ToList();
        foreach (var f in findings) ctx.Note($"layout ({what}): {f}");
        if (findings.Count > 0 && LayoutAudit.IsStrict(root is Window w && w.Content is Control c && root is not PasswordDialog ? c.GetType() : root.GetType()))
            ctx.Problem($"layout ({what}): {findings.Count} finding(s)");
    }
}
