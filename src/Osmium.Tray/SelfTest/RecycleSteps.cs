using System.Runtime.Versioning;
using Osmium.Desktop.Jobs;
using Osmium.Tray.Host;
using Osmium.Tray.Platform;

namespace Osmium.Tray.SelfTest;

/// <summary>
/// The self-test's Recycle Bin checks, run by the tray process after the window process has exited: the shell recycler
/// itself (a refused item stays, a folder moves, a saved page and its "_files" folder move one at a time), then a
/// compression job with "Move originals to the Recycle Bin" on. Everything they move or keep lies in a temporary folder
/// of their own, deleted at the end; what they move goes to the Recycle Bin of the machine running the test.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class RecycleSteps
{
    private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Runs both checks; each writes "ok", "FAIL" or "note" lines through <paramref name="line"/>.</summary>
    public static async Task RunAsync(TrayHost host, Action<string> line)
    {
        string root = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "osmium-selftest-recycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            try { ShellRecycler(root, line); }
            catch (Exception e) when (e is not OutOfMemoryException) { line("FAIL  Recycle Bin, the shell recycler: " + e.Message); }
            try { await CompressionJobAsync(host, root, line); }
            catch (Exception e) when (e is not OutOfMemoryException) { line("FAIL  Recycle Bin option, a compression job: " + e.Message); }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { line("note  the Recycle Bin checks' folder could not be deleted: " + e.Message); }
        }
    }

    /// <summary><paramref name="path"/>, after checking that it lies inside the checks' own folder.</summary>
    private static string Own(string root, string path) =>
        Path.GetFullPath(path).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? path : throw new InvalidOperationException($"{path} is outside the self-test's folder");

    /// <summary>A page saved with "Webpage, complete": the shell treats the page and its "_files" folder as connected.</summary>
    private static string SavedPage(string root, string folder, string name)
    {
        Directory.CreateDirectory(Path.Combine(folder, name + "_files"));
        File.WriteAllText(Path.Combine(folder, name + "_files", "style.css"), "body { margin: 0 }");
        string page = Own(root, Path.Combine(folder, name + ".html"));
        File.WriteAllText(page, $"<html><head><link rel=\"stylesheet\" href=\"{name}_files/style.css\"></head><body>A saved page.</body></html>");
        return page;
    }

    private static void ShellRecycler(string root, Action<string> line)
    {
        // Before the shell deletes anything: no Recycle Bin, no path, or a canceled job means the item stays.
        const uint recycle = Platform.ShellRecycler.TSF_DELETE_RECYCLE_IF_POSSIBLE;
        Func<string, string?> unchanged = _ => null;
        static int Ask(Func<string, string?> recheck, CancellationToken ct, uint flags) =>
            new RecycleSink(new RecycleGate(recheck, ct, Platform.ShellRecycler.Key), null).PreDeleteItem(flags, 0);
        if (Ask(unchanged, CancellationToken.None, 0) != Platform.ShellRecycler.Refuse
            || Ask(unchanged, CancellationToken.None, recycle) != Platform.ShellRecycler.Refuse
            || Ask(unchanged, new CancellationToken(canceled: true), recycle) != Platform.ShellRecycler.Refuse)
            throw new InvalidOperationException("the Recycle Bin gate would allow a delete it must refuse");
        string folder = Own(root, Path.Combine(root, "direct", "a folder"));
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "sub", "file.txt"), "Moved to the Recycle Bin by the Osmium UI self-test.");
        var recycler = new Platform.ShellRecycler();
        if (recycler.DriveTypeOf(folder) is var drive and not DriveType.Fixed)
            throw new InvalidOperationException($"the temporary folder is on a {drive} drive, not a fixed one");

        // Refused at the last moment (as for an item that changed): the shell must leave it where it is.
        string refused = Own(root, Path.Combine(root, "direct", "refused"));
        Directory.CreateDirectory(refused);
        File.WriteAllText(Path.Combine(refused, "file.txt"), "Must stay where it is.");
        var refusal = recycler.Recycle([refused], _ => "it changed after it was read", CancellationToken.None).Single();
        if (refusal.Recycled || !File.Exists(Path.Combine(refused, "file.txt")))
            throw new InvalidOperationException("the shell moved an item that the progress sink refused: " + refusal.Reason);
        if (refusal.Reason != "checked again just before it moved: it changed after it was read")
            throw new InvalidOperationException("the refused item was not refused by the last check before it moved: " + refusal.Reason);

        var outcome = recycler.Recycle([folder], unchanged, CancellationToken.None).Single();
        if (!outcome.Recycled) throw new InvalidOperationException("the folder was not moved to the Recycle Bin: " + outcome.Reason);
        if (Directory.Exists(folder)) throw new InvalidOperationException("the folder is still in place");
        if (recycler.LastPreDeletes == 0) throw new InvalidOperationException("the shell moved the folder without asking the progress sinks first");
        if (outcome.BinPath is not { } binPath || !Directory.Exists(binPath))
            throw new InvalidOperationException($"the shell named no Recycle Bin item that exists ({outcome.BinPath ?? "no path"})");

        // A page and its connected "_files" folder: each moves alone, and the other one stays.
        string page = SavedPage(root, Path.Combine(root, "direct", "page"), "page");
        string pageFiles = Path.Combine(Path.GetDirectoryName(page)!, "page_files");
        var pageOutcome = recycler.Recycle([page], unchanged, CancellationToken.None).Single();
        if (!pageOutcome.Recycled || File.Exists(page)) throw new InvalidOperationException("the page was not moved to the Recycle Bin: " + pageOutcome.Reason);
        if (!File.Exists(Path.Combine(pageFiles, "style.css"))) throw new InvalidOperationException("the page's \"_files\" folder went along with the page");
        string other = SavedPage(root, Path.Combine(root, "direct", "other"), "other");
        string otherFiles = Own(root, Path.Combine(Path.GetDirectoryName(other)!, "other_files"));
        var filesOutcome = recycler.Recycle([otherFiles], unchanged, CancellationToken.None).Single();
        if (!filesOutcome.Recycled || Directory.Exists(otherFiles)) throw new InvalidOperationException("the \"_files\" folder was not moved to the Recycle Bin: " + filesOutcome.Reason);
        if (!File.Exists(other)) throw new InvalidOperationException("the page went along with its \"_files\" folder");
        line($"ok    Recycle Bin, the shell recycler: a refused item stayed, a folder moved (as {binPath}, after {recycler.LastPreDeletes} question(s) to the sinks), a page and its \"_files\" folder moved one at a time");
    }

    private static async Task CompressionJobAsync(TrayHost host, string root, Action<string> line)
    {
        string moved = Own(root, Path.Combine(root, "job", "originals"));
        string kept = Own(root, Path.Combine(root, "job", "kept"));
        string archive = Own(root, Path.Combine(root, "job", "originals.osa"));
        Directory.CreateDirectory(Path.Combine(moved, "sub"));
        File.WriteAllText(Path.Combine(moved, "a.txt"), string.Concat(Enumerable.Repeat("Compressed, then moved to the Recycle Bin.\n", 200)));
        File.WriteAllText(Path.Combine(moved, "sub", "b.txt"), "A second file.");
        Directory.CreateDirectory(kept);
        File.WriteAllText(Path.Combine(kept, "a.txt"), "Compressed, and kept with its folder.");
        File.WriteAllText(Path.Combine(kept, "Thumbs.db"), "Left out by the default exclude patterns."); // so the archive lacks a file of the folder
        string page = SavedPage(root, Path.Combine(root, "job"), "saved page"); // compressed alone: its "_files" folder must stay
        string pageFiles = Path.Combine(root, "job", "saved page_files");

        // The run's own settings (the self-test's data folder): the option is turned on for this job, then off again.
        var on = host.Settings.Clone();
        on.Compression.RecycleOriginals = true;
        host.SaveSettings(on);
        try
        {
            var id = host.Jobs.Enqueue(new JobRequest { Kind = JobKind.Compress, Inputs = [moved, kept, page], Output = archive, Profile = "store" });
            var until = DateTime.UtcNow + JobTimeout;
            while (host.Jobs.Snapshot().FirstOrDefault(j => j.Id == id) is not { IsActive: false } && DateTime.UtcNow < until) await Task.Delay(100);
            var job = host.Jobs.Snapshot().FirstOrDefault(j => j.Id == id)
                ?? throw new InvalidOperationException("the job is not listed");
            if (job.IsActive) throw new InvalidOperationException($"the job did not end within {JobTimeout.TotalSeconds:0} seconds");
            var log = host.Jobs.GetLog(id);
            string why = string.Join(" | ", log.Where(l => l.StartsWith("kept ", StringComparison.Ordinal) || l.StartsWith("warning: ", StringComparison.Ordinal)));
            if (job.State != JobState.Completed) throw new InvalidOperationException($"the job ended {job.State}: {job.Error}");
            if (!File.Exists(archive)) throw new InvalidOperationException("the archive was not written");
            if (Directory.Exists(moved) || !log.Contains("moved to the Recycle Bin: " + moved))
                throw new InvalidOperationException("the compressed folder was not moved to the Recycle Bin: " + why);
            if (!File.Exists(Path.Combine(kept, "Thumbs.db")) || !log.Any(l => l.StartsWith($"kept {kept}: ", StringComparison.Ordinal) && l.Contains("Thumbs.db", StringComparison.Ordinal)))
                throw new InvalidOperationException("the folder holding an excluded file was not kept: " + why);
            if (File.Exists(page) || !log.Contains("moved to the Recycle Bin: " + page))
                throw new InvalidOperationException("the compressed page was not moved to the Recycle Bin: " + why);
            if (!File.Exists(Path.Combine(pageFiles, "style.css")))
                throw new InvalidOperationException("the page's \"_files\" folder, which was not compressed, went along with the page");
            if (job.Recycle != new RecycleSummary(2, 1)) throw new InvalidOperationException($"the job reported \"{job.Recycle}\" instead of 2 moved, 1 kept");
            line($"ok    Recycle Bin option, a compression job: originals {job.Recycle}");
        }
        finally
        {
            var off = host.Settings.Clone();
            off.Compression.RecycleOriginals = false;
            host.SaveSettings(off);
        }
    }
}
