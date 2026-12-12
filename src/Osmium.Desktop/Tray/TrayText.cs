using System.Globalization;
using Osmium.Core.Text;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;

namespace Osmium.Desktop.Tray;

/// <summary>Text for the notification-area icon and balloons (limits enforced by Windows), and the words for how a
/// finished job ended, which the Jobs page and the recent-jobs menu use too.</summary>
public static class TrayText
{
    public const int TooltipMax = 127, BalloonTitleMax = 63, BalloonBodyMax = 255;

    /// <summary>At most <paramref name="max"/> characters, ending in "…" when cut; never splits a surrogate pair or an
    /// escape marker (<see cref="DisplayText.Truncate"/>).</summary>
    public static string Truncate(string s, int max) => DisplayText.Truncate(s, max);

    /// <summary>A job's name as the menu, tooltip and balloons show it: characters that change how text looks or where
    /// it goes (bidirectional controls, line breaks) are made visible.</summary>
    public static string Name(JobSnapshot j) => DisplayText.Escape(j.Name);

    /// <summary><see cref="Name(JobSnapshot)"/> in at most <paramref name="max"/> characters, never cut inside a marker.</summary>
    public static string Name(JobSnapshot j, int max) => DisplayText.Escape(j.Name, Math.Max(1, max));

    /// <summary>Text for a menu item: '&amp;' would otherwise underline the next letter instead of showing (file names).</summary>
    public static string MenuText(string s) => s.Replace("&", "&&", StringComparison.Ordinal);

    /// <summary>The question asked before Osmium exits, or null when nothing would be lost.</summary>
    /// <param name="jobsRunning">Jobs are queued or running (and "Confirm exit while jobs run" is on).</param>
    /// <param name="unsavedPages">Pages with unsaved edits, e.g. "Settings", "Rules".</param>
    /// <param name="operations">The window's own operations that run (a Lab run…); exiting stops them.</param>
    public static string? ExitQuestion(bool jobsRunning, IReadOnlyList<string> unsavedPages, IReadOnlyList<string>? operations = null)
    {
        var lines = new List<string>();
        if (jobsRunning) lines.Add("Jobs are still running. Exiting cancels them.");
        if (operations is { Count: > 0 })
            lines.Add(operations.Count == 1 ? $"{operations[0]} is still running. Exiting stops it."
                : $"{string.Join(", ", operations.Take(operations.Count - 1))} and {operations[^1]} are still running. Exiting stops them.");
        if (unsavedPages.Count > 0)
        {
            string names = unsavedPages.Count == 1 ? unsavedPages[0] : string.Join(", ", unsavedPages.Take(unsavedPages.Count - 1)) + " and " + unsavedPages[^1];
            lines.Add($"Unsaved changes on the {names} {(unsavedPages.Count == 1 ? "page" : "pages")} will be lost.");
        }
        return lines.Count == 0 ? null : string.Join("\n", lines) + "\n\nExit Osmium?";
    }

    public static string Bytes(long b) => Units.Size(b, SizeStyle.Short);

    public static string Duration(TimeSpan t) => Units.CompactDuration(t.TotalSeconds);

    /// <summary>"59s", "1m 05s", "2h 03m"; "?" for a number that is not one.</summary>
    public static string Duration(double seconds) => Units.CompactDuration(seconds);

    private static string Percent(double f) => (double.IsFinite(f) ? Math.Clamp(f, 0, 1) : 0).ToString("P0", CultureInfo.InvariantCulture);

    private static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n.ToString("N0", CultureInfo.InvariantCulture)} {many}";

    public static string Tooltip(IReadOnlyList<JobSnapshot> jobs)
    {
        var active = jobs.Where(j => j.State is JobState.Running or JobState.Paused).ToList();
        int queued = jobs.Count(j => j.State == JobState.Queued);
        if (active.Count == 0 && queued == 0) return "Osmium — idle";
        var j0 = active.FirstOrDefault();
        if (j0 is null) return Truncate($"Osmium — {queued} queued", TooltipMax);
        string what = j0.State == JobState.Paused ? "paused" : j0.Phase.ToLowerInvariant();
        // With an unknown total there is no percentage to give.
        string head = j0.BytesTotal == 0 && j0.BytesIn > 0 ? $"Osmium — {what}: " : $"Osmium — {what} {Percent(j0.Fraction)}: ";
        // The queue count is kept whole; only the name is shortened.
        string tail = queued > 0 ? $" (+{queued} queued)" : "";
        return Truncate(head + Name(j0, Math.Max(8, TooltipMax - head.Length - tail.Length)) + tail, TooltipMax);
    }

    /// <summary>
    /// The tooltip with a problem that needs attention (e.g. an invalid cluster key) as a second line. The job
    /// line is shortened first, so the warning stays readable within <see cref="TooltipMax"/>.
    /// </summary>
    public static string Tooltip(IReadOnlyList<JobSnapshot> jobs, string? warning)
    {
        string tip = Tooltip(jobs);
        if (string.IsNullOrWhiteSpace(warning)) return tip;
        string w = Truncate(warning.Trim(), 70);
        return Truncate(tip, TooltipMax - 1 - w.Length) + "\n" + w;
    }

    /// <summary>"N items not extracted" (extract), "N items not checked" (test) or "N files left out" (compress); null
    /// when nothing was left out.</summary>
    public static string? LeftOutText(JobSnapshot j) => j.LeftOut <= 0 ? null
        : j.Kind == JobKind.Compress ? Count(j.LeftOut, "file left out", "files left out")
        : j.Kind == JobKind.Test ? Count(j.LeftOut, "item not checked", "items not checked")
        : Count(j.LeftOut, "item not extracted", "items not extracted");

    /// <summary>The balloon of one finished job; <c>Error</c> asks for the error balloon (see <see cref="CompletionKind"/>
    /// for the warning balloon of a job that left something out). "Archive OK — every file verified" only when every
    /// file was.</summary>
    public static (string Title, string Body, bool Error) Completion(JobSnapshot j)
    {
        // Half a balloon at most, so what follows the name is never cut.
        string name = Name(j, BalloonBodyMax / 2);
        string? left = j.State == JobState.Completed ? LeftOutText(j) : null;
        const string See = " Open Osmium to see the list.";
        string warned = $"{name} — {Count(j.Warnings, "warning", "warnings")}. Open Osmium to see the log.";
        return j.State switch
        {
            JobState.Completed when j.Kind == JobKind.Compress && left is not null => (
                Truncate("Compression finished — " + left, BalloonTitleMax), WithOriginals(name + "." + See, j.Recycle), false),
            JobState.Completed when j.Kind == JobKind.Compress && j.Warnings > 0 => (
                Truncate("Compression finished with warnings", BalloonTitleMax), WithOriginals(warned, j.Recycle), false),
            JobState.Completed when j.Kind == JobKind.Compress => (
                Truncate("Compression finished", BalloonTitleMax),
                WithOriginals($"{name} — {Bytes(j.BytesIn)} → {Bytes(j.BytesOut)} ({(1 - j.Ratio).ToString("P0", CultureInfo.InvariantCulture)} smaller) in {Duration(j.Elapsed)}", j.Recycle), false),
            JobState.Completed when j.Kind == JobKind.Test && left is not null =>
                (Truncate("Archive read — " + left, BalloonTitleMax), Truncate(name + "." + See, BalloonBodyMax), false),
            JobState.Completed when j.Kind == JobKind.Test && j.Warnings > 0 =>
                (Truncate("Archive read with warnings", BalloonTitleMax), Truncate(warned, BalloonBodyMax), false),
            JobState.Completed when j.Kind == JobKind.Test && j.Unverified > 0 => ("Archive read",
                Truncate($"{name} — read completely; {Count(j.Unverified, "file has", "files have")} no stored checksum.", BalloonBodyMax), false),
            JobState.Completed when j.Kind == JobKind.Test => ("Archive OK", Truncate($"{name} — every file verified.", BalloonBodyMax), false),
            JobState.Completed when left is not null =>
                (Truncate("Extraction finished — " + left, BalloonTitleMax), Truncate(name + "." + See, BalloonBodyMax), false),
            JobState.Completed when j.Warnings > 0 =>
                (Truncate("Extraction finished with warnings", BalloonTitleMax), Truncate(warned, BalloonBodyMax), false),
            JobState.Completed => ("Extraction finished", Truncate($"{name} — {Bytes(j.BytesIn)} extracted in {Duration(j.Elapsed)}", BalloonBodyMax), false),
            JobState.Canceled => ("Job canceled", Truncate(j.Error is { } why ? $"{name}: {why}" : name, BalloonBodyMax), false),
            _ => (Truncate($"{j.Kind} failed", BalloonTitleMax), Truncate($"{name}: {j.Error}", BalloonBodyMax), true),
        };
    }

    /// <summary>Which balloon a finished job gets: Error for a failure, Warning when items were left out or the job
    /// gave warnings, otherwise Info.</summary>
    public static NotifyKind CompletionKind(JobSnapshot j) =>
        j.State == JobState.Failed ? NotifyKind.Error
        : j.State == JobState.Completed && (j.LeftOut > 0 || j.Warnings > 0) ? NotifyKind.Warning
        : NotifyKind.Info;

    /// <summary>The balloon for several jobs that finished close together, counted by how they ended: "3 jobs completed",
    /// "2 completed, 1 failed, 1 canceled", ", 1 with items left out", and the space compression saved.</summary>
    public static (string Title, string Body) Aggregate(IReadOnlyList<JobSnapshot> finished)
    {
        long saved = finished.Where(j => j.Kind == JobKind.Compress && j.State == JobState.Completed).Sum(j => Math.Max(0, j.BytesIn - j.BytesOut));
        int completed = finished.Count(j => j.State == JobState.Completed), failed = finished.Count(j => j.State == JobState.Failed),
            canceled = finished.Count(j => j.State == JobState.Canceled), leftOut = finished.Count(j => j.State == JobState.Completed && j.LeftOut > 0);
        var parts = new List<(int N, string Word)>();
        if (completed > 0) parts.Add((completed, "completed"));
        if (failed > 0) parts.Add((failed, "failed"));
        if (canceled > 0) parts.Add((canceled, "canceled"));
        string body = parts.Count == 1 ? $"{parts[0].N} jobs {parts[0].Word}" : string.Join(", ", parts.Select(p => $"{p.N} {p.Word}"));
        body += (leftOut > 0 ? $", {leftOut} with items left out" : "") + (saved > 0 ? $" — {Bytes(saved)} saved" : "");
        var recycled = finished.Select(j => j.Recycle).OfType<RecycleSummary>().ToList();
        var originals = recycled.Count == 0 ? null
            : new RecycleSummary(recycled.Sum(r => r.Moved), recycled.Sum(r => r.Kept), recycled.Sum(r => r.Gone), recycled.Sum(r => r.Others));
        return ("Osmium", WithOriginals(body, originals));
    }

    /// <summary>What happened to the originals of a job that moves them to the Recycle Bin: "Originals: 2 moved to the Recycle Bin, 1 kept".</summary>
    public static string Originals(RecycleSummary r) => "Originals: " + r;

    /// <summary>The outcome of a completed job that gave warnings (each is in its log).</summary>
    public const string CompletedWithWarnings = "Completed with warnings";

    /// <summary>The Jobs page's and the recent-jobs menu's status of a finished job: its outcome or error, what it left
    /// out, and what happened to its originals.</summary>
    public static string FinishedStatus(JobSnapshot j)
    {
        if (j.State == JobState.Failed || (j.State == JobState.Canceled && j.Error is not null)) return j.Error ?? j.Phase;
        string status = j.State != JobState.Completed ? j.Phase
            : LeftOutText(j) is { } left ? "Completed — " + left
            : j.Kind == JobKind.Test && j.Unverified > 0 ? $"Read completely — {Count(j.Unverified, "file has", "files have")} no stored checksum"
            : j.Warnings > 0 ? CompletedWithWarnings
            : j.Phase;
        return j.Recycle is { } r ? $"{status}. {Originals(r)}" : status;
    }

    /// <summary>A balloon body with the originals' line last, kept whole when the body has to be shortened.</summary>
    private static string WithOriginals(string body, RecycleSummary? recycle)
    {
        if (recycle is null) return Truncate(body, BalloonBodyMax);
        string line = "\n" + Originals(recycle);
        return Truncate(body, BalloonBodyMax - line.Length) + line;
    }

    /// <summary>Ring progress bucket (0..25) used to pick a pre-rendered tray frame; 0 for a fraction that is not a number.</summary>
    public static int Bucket(double fraction) => double.IsFinite(fraction) ? (int)Math.Clamp(Math.Round(fraction * 25), 0, 25) : 0;
}
