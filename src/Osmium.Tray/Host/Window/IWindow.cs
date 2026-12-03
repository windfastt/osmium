namespace Osmium.Tray.Host.Window;

/// <summary>
/// What the tray process asks of the window process, over the link (5.8): pages, questions, password prompts and
/// pickers. The window process is started when a request needs it and shows questions one at a time, in order, without
/// a main window when none is open. If the window process ends or stops responding while a request is pending, the
/// request completes with its safe outcome: a question answers its default that writes nothing (false), a password
/// prompt and a picker count as cancelled (null or empty). Every member may be called from the tray's message-loop
/// thread except <see cref="AskFromWorker"/>, which is for job threads only.
/// </summary>
public interface IWindow
{
    /// <summary>Shows the main window on <paramref name="page"/> (a name from the window's page list), starting the
    /// window process if needed; <paramref name="select"/> names what to select there (a job's id on Jobs). Completes
    /// once the request was delivered.</summary>
    Task ShowAsync(string page, string? select = null);

    /// <summary>Shows the Archives page with <paramref name="path"/> open.</summary>
    Task OpenArchiveAsync(string path);

    /// <summary>Shows the Compress page with <paramref name="paths"/> added.</summary>
    Task AddPathsAsync(IEnumerable<string> paths);

    /// <summary>A question with two answers; true for <paramref name="yes"/>. <paramref name="title"/> names the job or
    /// archive. The default button is <paramref name="no"/> unless <paramref name="yesIsDefault"/>.</summary>
    Task<bool> AskAsync(string text, string yes, string no, string title, bool yesIsDefault);

    /// <summary><see cref="AskAsync"/> for a job thread: blocks until answered. Throws when called on the tray's
    /// message-loop thread.</summary>
    bool AskFromWorker(string text, string yes, string no, string title, bool yesIsDefault);

    /// <summary>The password dialog; null when cancelled. <paramref name="confirm"/> asks twice (a new archive);
    /// <paramref name="retry"/> says the last one was wrong.</summary>
    Task<string?> AskPasswordAsync(string prompt, bool confirm, bool retry);

    /// <summary>The save picker; null when cancelled.</summary>
    Task<string?> PickSaveFileAsync(string title, string? suggestedName, IReadOnlyList<string> fileTypes);

    /// <summary>The folder picker; null when cancelled.</summary>
    Task<string?> PickFolderAsync(string title);

    /// <summary>The open picker; empty when cancelled.</summary>
    Task<IReadOnlyList<string>> PickFilesAsync(string title, IReadOnlyList<string> fileTypes, bool multiple);

    /// <summary>The names of the pages holding unsaved edits, in navigation order; empty when no window process runs.</summary>
    Task<IReadOnlyList<string>> UnsavedPagesAsync();

    /// <summary>The window's own operations that run (open a file, Recover files, a Lab run…); empty when none.</summary>
    Task<IReadOnlyList<string>> RunningOperationsAsync();

    /// <summary>Ends the window process: its operations are cancelled, the clipboard flushed, its last log lines sent.
    /// Completes once it has gone (after at most 10 s it is ended).</summary>
    Task ExitAsync();
}
