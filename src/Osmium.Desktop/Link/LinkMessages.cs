using System.Text.Json.Serialization;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Link;

/// <summary>
/// Marks a message kind that can carry a secret (a password, a job request with its password, settings edits, the
/// cluster key). On every log and exception path of either end, a marked message is written as its kind and length
/// only, never its body.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LinkSecretAttribute : Attribute;

/// <summary>Whether a process runs normally or as an isolated self-test or probe run (the handshake carries it).</summary>
public enum LinkMode { Normal, SelfTest }

/// <summary>The kind of a notification-area balloon.</summary>
public enum NotifyKind { Info, Warning, Error }

/// <summary>What the window asks the tray to do with one job or with all of them.</summary>
public enum JobAction { Pause, Resume, Cancel, PauseAll, ResumeAll, ClearFinished }

/// <summary>The parts of the state the tray sends on connect, one after another, each list paged.</summary>
public enum StatePart { Jobs, History, Settings, Staging, WatchFolders, Cluster, Status, Log }

/// <summary>
/// One message on the link. <see cref="Id"/> numbers a request (per sender, from 1); a reply carries the request's id
/// in <see cref="ReplyTo"/>. Requests are delivered and processed in the order they were sent, on both ends.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "message", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
// Both directions: the handshake, the heartbeat and plain replies.
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(Welcome), "welcome")]
[JsonDerivedType(typeof(Busy), "busy")]
[JsonDerivedType(typeof(Heartbeat), "heartbeat")]
[JsonDerivedType(typeof(HeartbeatReply), "heartbeat-reply")]
[JsonDerivedType(typeof(Done), "done")]
[JsonDerivedType(typeof(Failed), "failed")]
// Tray to window: state and changes.
[JsonDerivedType(typeof(JobsPage), "jobs-page")]
[JsonDerivedType(typeof(HistoryPage), "history-page")]
[JsonDerivedType(typeof(SettingsState), "settings-state")]
[JsonDerivedType(typeof(StagingPage), "staging-page")]
[JsonDerivedType(typeof(WatchFoldersPage), "watch-page")]
[JsonDerivedType(typeof(ClusterStateMessage), "cluster-state")]
[JsonDerivedType(typeof(StatusLine), "status")]
[JsonDerivedType(typeof(LogPage), "log-page")]
[JsonDerivedType(typeof(StateComplete), "state-complete")]
[JsonDerivedType(typeof(JobChanged), "job-changed")]
[JsonDerivedType(typeof(JobProgress), "job-progress")]
[JsonDerivedType(typeof(LogAppended), "log-appended")]
[JsonDerivedType(typeof(RulesChanged), "rules-changed")]
// Tray to window: requests.
[JsonDerivedType(typeof(ShowPage), "show")]
[JsonDerivedType(typeof(OpenArchive), "open-archive")]
[JsonDerivedType(typeof(AddPaths), "add-paths")]
[JsonDerivedType(typeof(AskQuestion), "ask")]
[JsonDerivedType(typeof(AskQuestionReply), "ask-reply")]
[JsonDerivedType(typeof(AskPasswordRequest), "ask-password")]
[JsonDerivedType(typeof(PasswordAnswer), "password-answer")]
[JsonDerivedType(typeof(PickRequest), "pick")]
[JsonDerivedType(typeof(PickReply), "pick-reply")]
[JsonDerivedType(typeof(UnsavedPagesRequest), "unsaved-pages")]
[JsonDerivedType(typeof(RunningOperationsRequest), "running-operations")]
[JsonDerivedType(typeof(NamesReply), "names")]
[JsonDerivedType(typeof(ExitWindow), "exit-window")]
[JsonDerivedType(typeof(MayExitReply), "may-exit-reply")]
// Window to tray: requests.
[JsonDerivedType(typeof(EnqueueJob), "enqueue")]
[JsonDerivedType(typeof(EnqueueReply), "enqueue-reply")]
[JsonDerivedType(typeof(ControlJob), "control-job")]
[JsonDerivedType(typeof(JobLogRequest), "job-log")]
[JsonDerivedType(typeof(JobLogReply), "job-log-reply")]
[JsonDerivedType(typeof(ApplySettings), "apply-settings")]
[JsonDerivedType(typeof(ApplySettingsReply), "apply-settings-reply")]
[JsonDerivedType(typeof(RepairExplorer), "repair-explorer")]
[JsonDerivedType(typeof(LoadRules), "load-rules")]
[JsonDerivedType(typeof(RulesText), "rules-text")]
[JsonDerivedType(typeof(SaveRules), "save-rules")]
[JsonDerivedType(typeof(SaveClusterKey), "save-cluster-key")]
[JsonDerivedType(typeof(RevealClusterKey), "reveal-cluster-key")]
[JsonDerivedType(typeof(ClusterKeyReply), "cluster-key")]
[JsonDerivedType(typeof(FindWorkers), "find-workers")]
[JsonDerivedType(typeof(StagingDecision), "staging-decision")]
[JsonDerivedType(typeof(CachedPasswordRequest), "cached-password")]
[JsonDerivedType(typeof(CachedPasswordReply), "cached-password-reply")]
[JsonDerivedType(typeof(RememberPassword), "remember-password")]
[JsonDerivedType(typeof(ForgetPassword), "forget-password")]
[JsonDerivedType(typeof(NotifyRequest), "notify")]
[JsonDerivedType(typeof(FingerprintRequest), "fingerprint")]
[JsonDerivedType(typeof(EncodersRequest), "encoders")]
[JsonDerivedType(typeof(EncodersReply), "encoders-reply")]
[JsonDerivedType(typeof(TextReply), "text")]
[JsonDerivedType(typeof(ExitAppRequest), "exit-app")]
[JsonDerivedType(typeof(MayExitRequest), "may-exit")]
[JsonDerivedType(typeof(WindowLog), "window-log")]
[JsonDerivedType(typeof(SelfTestRequest), "selftest")]
public abstract record LinkMessage
{
    public long Id { get; init; }
    public long? ReplyTo { get; init; }
}

// ------------------------------------------------------------------ both directions

/// <summary>The window's first message: the protocol and build versions and the mode it asks for.</summary>
public sealed record Hello(int Protocol, string Build, LinkMode Mode, int ProcessId) : LinkMessage;
/// <summary>The tray's answer to <see cref="Hello"/>: accepted (its mode, which decides whether the window honours
/// self-test switches) or refused with the reason.</summary>
public sealed record Welcome(bool Accepted, LinkMode Mode, string? Reason) : LinkMessage;
/// <summary>Another window process is connected: the caller forwards <c>show</c> and exits.</summary>
public sealed record Busy : LinkMessage;
/// <summary>Sent by the tray every 5 s; the window's UI thread answers.</summary>
public sealed record Heartbeat : LinkMessage;
public sealed record HeartbeatReply : LinkMessage;
/// <summary>A request completed with nothing to return.</summary>
public sealed record Done : LinkMessage;
/// <summary>A request could not be done; <see cref="Reason"/> is for the user.</summary>
public sealed record Failed(string Reason) : LinkMessage;

// ------------------------------------------------------------------ tray to window: the state, paged

/// <summary>A page of a paged list; <see cref="Last"/> marks the last page of the part.</summary>
public abstract record PagedPart : LinkMessage
{
    public int Page { get; init; }
    public bool Last { get; init; } = true;
}

public sealed record JobsPage(IReadOnlyList<JobSnapshot> Jobs) : PagedPart;
public sealed record HistoryPage(IReadOnlyList<JobSnapshot> Jobs) : PagedPart;
/// <summary>The settings as the tray holds them, with the cluster key withheld (<see cref="ClusterKeySet"/> says
/// whether one is set; the key itself comes only through <see cref="RevealClusterKey"/>).</summary>
public sealed record SettingsState(OsmiumSettings Settings, bool ClusterKeySet) : LinkMessage
{
    /// <summary>What the last load of settings.json repaired or could not take (a value from a newer version, a damaged
    /// or unreadable file); the window shows it.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
public sealed record StagingPage(IReadOnlyList<StagingItem> Items) : PagedPart;
public sealed record WatchFoldersPage(IReadOnlyList<WatchFolderState> Folders) : PagedPart;
public sealed record ClusterStateMessage(ClusterState State) : LinkMessage;
/// <summary>The status line's segments ("Idle", "Profile: Balanced", "Worker: off").</summary>
public sealed record StatusLine(IReadOnlyList<string> Segments) : LinkMessage;
public sealed record LogPage(IReadOnlyList<LogEntry> Entries) : PagedPart;
/// <summary>Every part of the state on connect has been sent.</summary>
public sealed record StateComplete : LinkMessage;
/// <summary>A job's state changed (queued, running, paused, finished, failed, canceled): sent at once, never coalesced.</summary>
public sealed record JobChanged(JobSnapshot Job) : LinkMessage;
/// <summary>A running job's progress fields only, at most ten a second (the latest wins).</summary>
public sealed record JobProgress(Guid Job, string Phase, double Fraction, long BytesIn, long BytesOut, long BytesTotal,
    TimeSpan Elapsed, TimeSpan? Eta, string? Detail) : LinkMessage;
public sealed record LogAppended(IReadOnlyList<LogEntry> Entries) : LinkMessage;
/// <summary>rules.json was saved: pages that show the rules load them again.</summary>
public sealed record RulesChanged : LinkMessage;

// ------------------------------------------------------------------ tray to window: requests

/// <summary>Shows the main window on <see cref="Page"/>; <see cref="Select"/> names what to select there (a job's id
/// on Jobs), or null.</summary>
public sealed record ShowPage(string Page, string? Select = null) : LinkMessage;
public sealed record OpenArchive(string Path) : LinkMessage;
public sealed record AddPaths(IReadOnlyList<string> Paths) : LinkMessage;
/// <summary>A question with two answers; <see cref="Job"/> names the job or archive it is about (its title says so).</summary>
public sealed record AskQuestion(string Text, string Yes, string No, string Title, bool YesIsDefault, string? Job) : LinkMessage;
public sealed record AskQuestionReply(bool Yes) : LinkMessage;
public sealed record AskPasswordRequest(string Prompt, bool Confirm, bool Retry, string? Job) : LinkMessage;
/// <summary>The password typed, or null when the prompt was cancelled.</summary>
[LinkSecret]
public sealed record PasswordAnswer(string? Password) : LinkMessage;
public enum PickKind { SaveFile, Folder, Files }
public sealed record PickRequest(PickKind Kind, string Title, string? SuggestedName, IReadOnlyList<string> FileTypes, bool Multiple, string? Job) : LinkMessage;
/// <summary>The paths picked; empty when the picker was cancelled.</summary>
public sealed record PickReply(IReadOnlyList<string> Paths) : LinkMessage;
public sealed record UnsavedPagesRequest : LinkMessage;
public sealed record RunningOperationsRequest : LinkMessage;
public sealed record NamesReply(IReadOnlyList<string> Names) : LinkMessage;
/// <summary>The window process cancels its operations, flushes the clipboard, writes its temp session's record and
/// its last log lines, and exits (Exit, <c>--quit</c>, the end of the session).</summary>
public sealed record ExitWindow : LinkMessage;
/// <summary>The tray's answer to <see cref="MayExitRequest"/>: yes only with nothing in flight.</summary>
public sealed record MayExitReply(bool Yes) : LinkMessage;

// ------------------------------------------------------------------ window to tray: requests

/// <summary>Queues a job; the request carries its password.</summary>
[LinkSecret]
public sealed record EnqueueJob(JobRequest Request) : LinkMessage;
public sealed record EnqueueReply(Guid Job) : LinkMessage;
/// <summary>Pause, resume or cancel one job (<see cref="Job"/>), or act on all of them.</summary>
public sealed record ControlJob(JobAction Action, Guid? Job) : LinkMessage;
public sealed record JobLogRequest(Guid Job, int Page) : LinkMessage;
public sealed record JobLogReply(IReadOnlyList<string> Lines, bool Last) : LinkMessage;
/// <summary>Settings edits; the tray takes only the edited keys (<see cref="Settings.SettingsEdits.Apply"/>).</summary>
[LinkSecret]
public sealed record ApplySettings(SettingsChange Change) : LinkMessage;
/// <summary>Whether the edits were saved, and the reasons when not.</summary>
public sealed record ApplySettingsReply(bool Saved, IReadOnlyList<string> Errors) : LinkMessage;
public sealed record RepairExplorer : LinkMessage;
public sealed record LoadRules : LinkMessage;
public sealed record RulesText(string Json) : LinkMessage;
public sealed record SaveRules(string Json) : LinkMessage;
[LinkSecret]
public sealed record SaveClusterKey(string Key) : LinkMessage;
public sealed record RevealClusterKey : LinkMessage;
[LinkSecret]
public sealed record ClusterKeyReply(string Key) : LinkMessage;
public sealed record FindWorkers : LinkMessage;
/// <summary>Finish a staging record (<see cref="Finish"/> true) or leave it pending.</summary>
public sealed record StagingDecision(string Item, bool Finish) : LinkMessage;
/// <summary>Asks the tray's session cache for an archive's password.</summary>
public sealed record CachedPasswordRequest(string Path) : LinkMessage;
[LinkSecret]
public sealed record CachedPasswordReply(string? Password) : LinkMessage;
/// <summary>Hands a password to the tray's session cache ("Remember passwords until Osmium exits").</summary>
[LinkSecret]
public sealed record RememberPassword(string Path, string Password) : LinkMessage;
public sealed record ForgetPassword(string Path) : LinkMessage;
public sealed record NotifyRequest(NotifyKind Kind, string Title, string Body, string? Tag) : LinkMessage;
public sealed record FingerprintRequest : LinkMessage;
/// <summary>Which LZMA and Zstandard encoders the tray's jobs use, asked before the window's Lab first compresses, so
/// that it measures what jobs produce.</summary>
public sealed record EncodersRequest : LinkMessage;
/// <summary>The answer to <see cref="EncodersRequest"/>: why the jobs use the built-in encoders (the setting, a crash
/// in a native encoder), or null when they may use the native ones.</summary>
public sealed record EncodersReply(string? BuiltInReason) : LinkMessage;
public sealed record TextReply(string Text) : LinkMessage;
/// <summary>Exit Osmium, asking first when <see cref="Confirm"/> is set (the tray's question names the pages with
/// unsaved changes).</summary>
public sealed record ExitAppRequest(bool Confirm) : LinkMessage;
/// <summary>The window has been idle for the linger time: "may I exit?" (the first phase of its exit).</summary>
public sealed record MayExitRequest : LinkMessage;
/// <summary>The window's log lines, forwarded to the tray's log.</summary>
public sealed record WindowLog(IReadOnlyList<LogEntry> Entries) : LinkMessage;
/// <summary>A self-test run's request to the tray process (refused unless the link is in self-test mode):
/// <c>shoot-tray-menu</c> and <c>shoot-tray-frames</c> (<see cref="Data"/>: the PNG's file name; the reply's text is
/// "width height"), <c>tray-stats</c> (private bytes and handle counts) and <c>hand-over</c> (<see cref="Data"/>: the
/// window's failure count, then the queued tray checks, one per line).</summary>
public sealed record SelfTestRequest(string Action, string? Data) : LinkMessage;

// ------------------------------------------------------------------ the data the messages carry

/// <summary>Settings edits from the window: the working copy and the keys edited in it. The tray calls
/// <see cref="Settings.SettingsEdits.Apply"/> with them, so a setting changed elsewhere meanwhile is never overwritten.
/// A change whose <see cref="EditedKeys"/> do not include the cluster key carries none.</summary>
public sealed record SettingsChange(OsmiumSettings Working, IReadOnlyList<string> EditedKeys);

/// <summary>A pending staging record (an interrupted move of originals) as the window shows it.</summary>
public sealed record StagingItem(string Id, string Archive, string Description, DateTime Created);

/// <summary>A watch folder's state as the window shows it.</summary>
public sealed record WatchFolderState(string Folder, string Status, DateTime? LastRun, string? LastError);

/// <summary>The cluster worker's state: lending this PC, using workers, a status line, the warning announced once, and
/// while this PC lends itself, what its worker has done.</summary>
public sealed record ClusterState(bool Lending, bool UsingWorkers, string Status, string? Warning, WorkerFigures? Worker = null)
{
    public static ClusterState Off { get; } = new(false, false, "Off", null);
}

/// <summary>What this PC's worker has done since it started: the coordinators connected now, the tasks running and
/// done, and the bytes received.</summary>
public sealed record WorkerFigures(int Coordinators, int Running, long TasksDone, long BytesReceived);

/// <summary>One line of Osmium's log: local time, level ("info", "warn", "error") and the message.</summary>
public sealed record LogEntry(DateTime Time, string Level, string Message);
