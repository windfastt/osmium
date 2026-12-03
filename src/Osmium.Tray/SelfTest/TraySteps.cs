using System.Diagnostics;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;

namespace Osmium.Tray.SelfTest;

/// <summary>
/// The self-test's checks that run in the tray process after the window's harness has handed over, in the order the
/// window's steps queued them (by name, with their data). <see cref="KillWindowWithPendingQuestion"/> runs while the
/// window process is alive; the others run after it has exited. Each check writes "ok", "FAIL" or "skip" lines to the
/// self-test log and its entries to the manifest under the queuing step's id.
/// </summary>
public static class TraySteps
{
    /// <summary>Where the checks' lines go (the run sets it); a line starts with "ok    ", "FAIL  ", "skip  " or "note  ".</summary>
    internal static Action<string>? Line { get; set; }

    /// <summary>The window process's id while it runs (the run sets it); 0 when none runs.</summary>
    internal static Func<int>? WindowProcess { get; set; }

    /// <summary>Clipboard reader (the run sets it on Windows): the files on the clipboard, or null when it holds none.</summary>
    internal static Func<IReadOnlyList<string>?>? ClipboardFiles { get; set; }

    /// <summary>The exit clean-up of temp sessions (the run sets it once the tray has one); null: not in this build.</summary>
    internal static Action? ExitCleanup { get; set; }

    private static void Write(string line) => Line?.Invoke(line);
    private static void Ok(string what) => Write("ok    " + what);
    private static void Fail(string what) => Write("FAIL  " + what);

    /// <summary>Ends the window process while the question of job <paramref name="jobId"/> is pending; the job must get
    /// the outcome the crash rule names (its question's safe default), and the tray logs it. The run checks the outcome
    /// once the process is gone.</summary>
    public static void KillWindowWithPendingQuestion(Guid jobId)
    {
        int pid = WindowProcess?.Invoke() ?? 0;
        if (pid == 0) { Write($"skip  end the window with a question of job {jobId} pending: no window process runs"); return; }
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill();
            Write($"note  the window process ({pid}) was ended with a question of job {jobId} pending");
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Fail($"the window process ({pid}) could not be ended: {e.Message}");
        }
    }

    /// <summary>Reads the clipboard from the tray process: it must hold exactly <paramref name="paths"/> as files
    /// (the window process flushed it before it exited).</summary>
    public static void ExpectClipboardFiles(IReadOnlyList<string> paths)
    {
        if (ClipboardFiles is null) { Write("skip  the clipboard's files: no clipboard here"); return; }
        var held = ClipboardFiles();
        if (held is null) { Fail("the clipboard holds no files after the window process exited"); return; }
        var want = paths.Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var have = held.Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (want.SequenceEqual(have, StringComparer.OrdinalIgnoreCase)) Ok($"the clipboard still holds the {want.Count} copied file(s)");
        else Fail($"the clipboard holds {string.Join(", ", have)} instead of {string.Join(", ", want)}");
    }

    /// <summary>Every path in <paramref name="paths"/> exists.</summary>
    public static void ExpectFilesExist(IReadOnlyList<string> paths)
    {
        var missing = paths.Where(p => !File.Exists(p) && !Directory.Exists(p)).ToList();
        if (missing.Count == 0) Ok($"{paths.Count} path(s) exist");
        else Fail("missing: " + string.Join(", ", missing));
    }

    /// <summary>Runs the clean-up the tray does at exit (temp sessions of ended window processes).</summary>
    public static void RunExitCleanup()
    {
        if (ExitCleanup is null) { Write("skip  the exit clean-up: this build keeps no temp sessions"); return; }
        ExitCleanup();
        Ok("the exit clean-up ran");
    }

    /// <summary>No path in <paramref name="paths"/> exists any more.</summary>
    public static void ExpectFilesGone(IReadOnlyList<string> paths)
    {
        var left = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (left.Count == 0) Ok($"{paths.Count} path(s) are gone");
        else Fail("still there: " + string.Join(", ", left));
    }

    /// <summary>The run's <c>kept</c> folder holds <paramref name="relativePath"/>.</summary>
    public static void ExpectKept(string relativePath)
    {
        string path = Path.Combine(AppPaths.Local, "kept", relativePath);
        if (File.Exists(path) || Directory.Exists(path)) Ok("kept: " + relativePath);
        else Fail("not kept: " + relativePath);
    }

    /// <summary>Runs one queued check ("Name: data", as the window's harness queues it); false for an unknown name.</summary>
    internal static bool Run(string queued)
    {
        int colon = queued.IndexOf(':', StringComparison.Ordinal);
        string name = colon < 0 ? queued : queued[..colon];
        string data = colon < 0 ? "" : queued[(colon + 1)..].Trim();
        IReadOnlyList<string> List() => data.Length == 0 ? [] : data.Split('|');
        switch (name)
        {
            case nameof(KillWindowWithPendingQuestion):
                if (Guid.TryParse(data, out var job)) KillWindowWithPendingQuestion(job);
                else Fail("the job id is not valid: " + data);
                return true;
            case nameof(ExpectClipboardFiles): ExpectClipboardFiles(List()); return true;
            case nameof(ExpectFilesExist): ExpectFilesExist(List()); return true;
            case nameof(RunExitCleanup): RunExitCleanup(); return true;
            case nameof(ExpectFilesGone): ExpectFilesGone(List()); return true;
            case nameof(ExpectKept): ExpectKept(data); return true;
            default:
                Fail("an unknown tray check was queued: " + name);
                return false;
        }
    }
}
