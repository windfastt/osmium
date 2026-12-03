namespace Osmium.Tray.Host.Window;

/// <summary>
/// A window for tests on Linux: records every request in order (as "kind: details" lines in <see cref="Requests"/>)
/// and answers from scripted queues; with nothing scripted it gives the safe outcome (no, cancelled, empty).
/// Thread-safe.
/// </summary>
internal sealed class RecordingWindow : IWindow
{
    private readonly object _lock = new();
    private readonly List<string> _requests = [];

    /// <summary>The requests so far, oldest first.</summary>
    public IReadOnlyList<string> Requests { get { lock (_lock) return _requests.ToList(); } }

    /// <summary>Answers for <see cref="AskAsync"/> and <see cref="AskFromWorker"/>, in order.</summary>
    public Queue<bool> Answers { get; } = new();
    /// <summary>Answers for <see cref="AskPasswordAsync"/>, in order (null: cancelled).</summary>
    public Queue<string?> Passwords { get; } = new();
    /// <summary>Answers for the pickers, in order (empty: cancelled).</summary>
    public Queue<IReadOnlyList<string>> Picks { get; } = new();
    public IReadOnlyList<string> UnsavedPages { get; set; } = [];
    public IReadOnlyList<string> RunningOperations { get; set; } = [];

    private void Record(string line) { lock (_lock) _requests.Add(line); }

    private T Next<T>(Queue<T> queue, T safe) { lock (_lock) return queue.Count > 0 ? queue.Dequeue() : safe; }

    public Task ShowAsync(string page, string? select = null) { Record("show: " + page + (select is null ? "" : " / " + select)); return Task.CompletedTask; }
    public Task OpenArchiveAsync(string path) { Record("open-archive: " + path); return Task.CompletedTask; }
    public Task AddPathsAsync(IEnumerable<string> paths) { Record("add-paths: " + string.Join(" | ", paths)); return Task.CompletedTask; }

    public Task<bool> AskAsync(string text, string yes, string no, string title, bool yesIsDefault) =>
        Task.FromResult(AskFromWorker(text, yes, no, title, yesIsDefault));

    public bool AskFromWorker(string text, string yes, string no, string title, bool yesIsDefault)
    {
        Record($"ask: {title}: {text} [{yes}/{no}{(yesIsDefault ? ", yes default" : "")}]");
        return Next(Answers, false);
    }

    public Task<string?> AskPasswordAsync(string prompt, bool confirm, bool retry)
    {
        Record($"ask-password: {prompt}{(confirm ? " (confirm)" : "")}{(retry ? " (retry)" : "")}");
        return Task.FromResult(Next(Passwords, null));
    }

    public Task<string?> PickSaveFileAsync(string title, string? suggestedName, IReadOnlyList<string> fileTypes)
    {
        Record($"pick-save: {title}: {suggestedName}");
        return Task.FromResult(Next(Picks, []).FirstOrDefault());
    }

    public Task<string?> PickFolderAsync(string title)
    {
        Record("pick-folder: " + title);
        return Task.FromResult(Next(Picks, []).FirstOrDefault());
    }

    public Task<IReadOnlyList<string>> PickFilesAsync(string title, IReadOnlyList<string> fileTypes, bool multiple)
    {
        Record("pick-files: " + title);
        return Task.FromResult(Next(Picks, []));
    }

    public Task<IReadOnlyList<string>> UnsavedPagesAsync() => Task.FromResult(UnsavedPages);
    public Task<IReadOnlyList<string>> RunningOperationsAsync() => Task.FromResult(RunningOperations);
    public Task ExitAsync() { Record("exit"); return Task.CompletedTask; }
}
