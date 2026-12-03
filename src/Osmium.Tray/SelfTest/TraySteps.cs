namespace Osmium.Tray.SelfTest;

/// <summary>
/// The self-test's checks that run in the tray process after the window's harness has handed over, in the order the
/// window's steps queued them (by name, with their data). <see cref="KillWindowWithPendingQuestion"/> runs while the
/// window process is alive; the others run after it has exited. Each check writes "ok", "FAIL" or "skip" lines to the
/// self-test log and its entries to the manifest under the queuing step's id.
/// </summary>
public static class TraySteps
{
    /// <summary>Ends the window process while the question of job <paramref name="jobId"/> is pending; the job must get
    /// the outcome the crash rule names (its question's safe default), and the tray logs it.</summary>
    public static void KillWindowWithPendingQuestion(Guid jobId) { }

    /// <summary>Reads the clipboard from the tray process: it must hold exactly <paramref name="paths"/> as files
    /// (the window process flushed it before it exited).</summary>
    public static void ExpectClipboardFiles(IReadOnlyList<string> paths) { }

    /// <summary>Every path in <paramref name="paths"/> exists.</summary>
    public static void ExpectFilesExist(IReadOnlyList<string> paths) { }

    /// <summary>Runs the clean-up the tray does at exit (temp sessions of ended window processes).</summary>
    public static void RunExitCleanup() { }

    /// <summary>No path in <paramref name="paths"/> exists any more.</summary>
    public static void ExpectFilesGone(IReadOnlyList<string> paths) { }

    /// <summary>The run's <c>kept</c> folder holds <paramref name="relativePath"/>.</summary>
    public static void ExpectKept(string relativePath) { }
}
