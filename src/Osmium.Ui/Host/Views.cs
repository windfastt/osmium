using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;

namespace Osmium.Ui.Host;

/// <summary>
/// The jobs as the tray process holds them. Pages read <see cref="Snapshots"/> and <see cref="History"/> on the UI
/// thread; <see cref="Changed"/> is raised on the UI thread after the tray pushed a change (a running job's progress at
/// most ten times a second, every state change at once). Requests go to the tray over the link.
/// </summary>
public interface IJobsView
{
    IReadOnlyList<JobSnapshot> Snapshots { get; }
    /// <summary>Finished jobs from earlier sessions, newest last.</summary>
    IReadOnlyList<JobSnapshot> History { get; }
    event Action? Changed;
    /// <summary>Queues a job in the tray process; the new job's id. Throws <see cref="HostUnavailableException"/> while
    /// the tray process does not run.</summary>
    Task<Guid> EnqueueAsync(JobRequest request);
    void Pause(Guid id);
    void Resume(Guid id);
    void Cancel(Guid id);
    void PauseAll();
    void ResumeAll();
    void ClearFinished();
    /// <summary>A job's whole log, fetched page by page.</summary>
    Task<IReadOnlyList<string>> LogAsync(Guid id);
}

/// <summary>The settings as the tray process holds them, with the cluster key withheld.</summary>
public interface ISettingsView
{
    /// <summary>The settings in effect (a copy; never edited in place). Its cluster key is always empty: see
    /// <see cref="ClusterKeySet"/> and <see cref="IClusterView.RevealKeyAsync"/>.</summary>
    OsmiumSettings Current { get; }
    /// <summary>Whether a cluster key is set.</summary>
    bool ClusterKeySet { get; }
    /// <summary>What the last load of settings.json repaired or could not take (a value from a newer version, a damaged
    /// or unreadable file), for the Settings page to show; empty when nothing.</summary>
    IReadOnlyList<string> Warnings => [];
    event Action? Changed;
    /// <summary>Applies edits in the tray process, which takes only the edited keys and validates them as today;
    /// completes with the outcome.</summary>
    Task<ApplySettingsReply> ApplyAsync(SettingsChange change);
    /// <summary>Writes Explorer's integration again; null when it worked, otherwise the reason.</summary>
    Task<string?> RepairExplorerAsync();
}

/// <summary>rules.json, which only the tray process writes.</summary>
public interface IRulesView
{
    /// <summary>The rules document's text (the built-in example when there is none). Throws
    /// <see cref="HostRefusedException"/> with the tray's reason when it will not hand the document over (too large).</summary>
    Task<string> LoadAsync();
    /// <summary>rules.json was saved (by any page or the tray): pages that show it load it again. Raised on the UI thread.</summary>
    event Action? Changed { add { } remove { } }
    /// <summary>Saves the document; null when saved, otherwise why not (the document is checked as today).</summary>
    Task<string?> SaveAsync(string json);
}

/// <summary>The cluster worker, which runs in the tray process.</summary>
public interface IClusterView
{
    ClusterState State { get; }
    event Action? Changed;
    /// <summary>Saves a new cluster key; throws <see cref="HostRefusedException"/> with the reason when it is refused
    /// (an invalid key).</summary>
    Task SaveKeyAsync(string key);
    /// <summary>The cluster key itself, only when the user presses Show or Copy.</summary>
    Task<string> RevealKeyAsync();
    /// <summary>Workers found on the local network ("host:port").</summary>
    Task<IReadOnlyList<string>> FindWorkersAsync();
}

/// <summary>Interrupted moves of originals that wait for the user's decision.</summary>
public interface IStagingView
{
    IReadOnlyList<StagingItem> Pending { get; }
    event Action? Changed;
    Task FinishAsync(string id);
    Task LeaveAsync(string id);
}

/// <summary>The watch folders' states.</summary>
public interface IWatchFoldersView
{
    /// <summary>The state of <paramref name="folder"/>; null when it is not watched.</summary>
    WatchFolderState? StateOf(string folder);
    event Action? Changed;
}

/// <summary>Osmium's log as the tray process holds it (the last 2,000 entries, then each new one).</summary>
public interface ILogView
{
    /// <summary>The newest entries of this connection, oldest first; older ones are dropped past a limit.</summary>
    IReadOnlyList<LogEntry> Entries { get; }

    /// <summary>How many entries this connection has received, dropped ones included: <see cref="Entries"/>[i] is entry
    /// number <c>Received - Entries.Count + i</c>.</summary>
    long Received { get; }

    /// <summary>Changes each time the tray process sends its lines again from the start (a new connection).</summary>
    int Connection { get; }

    event Action? Changed;
}

/// <summary>The tray process refused a request; <see cref="Exception.Message"/> is its reason, for the user.</summary>
public sealed class HostRefusedException(string reason) : InvalidOperationException(reason);

/// <summary>The tray process does not run (the link is down): the action waits until it runs again.</summary>
public sealed class HostUnavailableException()
    : InvalidOperationException("Osmium stopped running in the notification area. Jobs, settings and Explorer commands wait until it runs again.");
