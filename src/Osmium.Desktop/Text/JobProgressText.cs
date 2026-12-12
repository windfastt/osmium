using System.Globalization;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Tray;

namespace Osmium.Desktop.Text;

/// <summary>The kind of dot a job's state gets on the Jobs page (its colour only repeats the word).</summary>
public enum JobStateKind { Queued, Live, Warning, Success, Danger, Muted }

/// <summary>The Jobs page's words for a job's progress and state, from its snapshot only.</summary>
public static class JobProgressText
{
    /// <summary>The total is unknown (<see cref="JobSnapshot.BytesTotal"/> 0 while bytes are read), or a running job
    /// has reported nothing yet: the meter moves without a value.</summary>
    public static bool IsIndeterminate(JobSnapshot j) =>
        j.State is JobState.Running or JobState.Paused && (j.BytesTotal == 0 || (j.Fraction <= 0 && j.BytesIn == 0));

    /// <summary>"Compressing · 32 MB of 120 MB · 2.0 MB/s · 14s left · 29 %", "Paused at 29 % · 32 MB of 120 MB",
    /// "Extracting · 32 MB read so far · 2.0 MB/s", "Starting", "Queued", or the finished status.</summary>
    public static string Line(JobSnapshot j, CultureInfo c)
    {
        string pct = Math.Clamp(j.Fraction, 0, 1).ToString("P0", c);
        string? speed = j.Elapsed.TotalSeconds >= 1 && j.BytesIn > 0 ? TrayText.Bytes((long)(j.BytesIn / j.Elapsed.TotalSeconds)) + "/s" : null;
        switch (j.State)
        {
            case JobState.Queued: return "Queued";
            case JobState.Running or JobState.Paused:
                bool paused = j.State == JobState.Paused;
                if (j.BytesTotal == 0 && j.BytesIn > 0)
                    return paused ? $"Paused · {TrayText.Bytes(j.BytesIn)} read so far"
                        : Join(j.Phase, $"{TrayText.Bytes(j.BytesIn)} read so far", speed);
                if (j.BytesIn == 0 && j.Fraction <= 0) return paused ? "Paused" : j.Phase is { Length: > 0 } ph && ph != "Queued" ? ph : "Starting";
                string sizes = j.BytesTotal > 0 ? $"{TrayText.Bytes(j.BytesIn)} of {TrayText.Bytes(j.BytesTotal)}" : "";
                if (paused) return Join($"Paused at {pct}", sizes);
                return Join(j.Phase, sizes, speed, j.Eta is { } eta ? TrayText.Duration(eta) + " left" : null, pct);
            default: return TrayText.FinishedStatus(j);
        }
    }

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>The state's word and its dot: Queued, Running, Paused, Completed (with items left out or with
    /// warnings: a warning), Failed, Canceled.</summary>
    public static (string Word, JobStateKind Kind) State(JobSnapshot j) => j.State switch
    {
        JobState.Queued => ("Queued", JobStateKind.Queued),
        JobState.Running => ("Running", JobStateKind.Live),
        JobState.Paused => ("Paused", JobStateKind.Warning),
        JobState.Completed when j.LeftOut > 0 || j.Warnings > 0 => ("Completed", JobStateKind.Warning),
        JobState.Completed => ("Completed", JobStateKind.Success),
        JobState.Failed => ("Failed", JobStateKind.Danger),
        _ => ("Canceled", JobStateKind.Muted),
    };
}
