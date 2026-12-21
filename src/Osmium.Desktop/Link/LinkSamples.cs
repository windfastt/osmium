using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Link;

/// <summary>
/// One message of every kind, with fixed values: the parity document writes them, and tests check that each kind
/// round-trips and that a marker put into every string field never reaches a log line.
/// </summary>
public static class LinkSamples
{
    /// <param name="text">Put into every string field (a marker secret in tests).</param>
    public static IEnumerable<LinkMessage> All(string text = "sample <&> é")
    {
        var created = new DateTime(2026, 12, 2, 10, 30, 0, DateTimeKind.Utc);
        var job = new JobSnapshot(new Guid("0f8fad5b-d9cb-469f-a165-70867728950e"), text, JobKind.Compress, JobState.Running, text, 0.29,
            1000, 400, 4000, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4), text, null, text, created, [text])
        { Recycle = new RecycleSummary(1, 2), LeftOut = 1, LeftOutDetails = [text] };
        var settings = new OsmiumSettings();
        settings.General.OutputFolder = text;
        var entry = new LogEntry(created, "info", text);
        long id = 0;
        T N<T>(T m) where T : LinkMessage => m with { Id = ++id };

        yield return N(new Hello(LinkProtocol.Version, text, LinkMode.Normal, 4242));
        yield return N(new Welcome(true, LinkMode.SelfTest, text));
        yield return N(new Busy());
        yield return N(new Heartbeat());
        yield return N(new HeartbeatReply { ReplyTo = 1 });
        yield return N(new Done { ReplyTo = 1 });
        yield return N(new Failed(text) { ReplyTo = 1 });
        yield return N(new JobsPage([job]) { Page = 0, Last = false });
        yield return N(new HistoryPage([job with { State = JobState.Completed }]));
        yield return N(new SettingsState(settings, ClusterKeySet: true));
        yield return N(new StagingPage([new StagingItem(text, text, text, created)]));
        yield return N(new WatchFoldersPage([new WatchFolderState(text, text, created, text)]));
        yield return N(new ClusterStateMessage(new ClusterState(true, false, text, text)));
        yield return N(new StatusLine([text, text]));
        yield return N(new LogPage([entry]));
        yield return N(new StateComplete());
        yield return N(new JobChanged(job));
        yield return N(new JobProgress(job.Id, text, 0.5, 1, 2, 3, TimeSpan.FromSeconds(2), null, text));
        yield return N(new LogAppended([entry]));
        yield return N(new RulesChanged());
        yield return N(new ShowPage(text, text));
        yield return N(new OpenArchive(text));
        yield return N(new AddPaths([text, text]));
        yield return N(new AskQuestion(text, text, text, text, false, text));
        yield return N(new AskQuestionReply(true));
        yield return N(new AskPasswordRequest(text, true, false, text));
        yield return N(new PasswordAnswer(text));
        yield return N(new PickRequest(PickKind.SaveFile, text, text, [text], false, text));
        yield return N(new PickReply([text]));
        yield return N(new UnsavedPagesRequest());
        yield return N(new RunningOperationsRequest());
        yield return N(new NamesReply([text]));
        yield return N(new ExitWindow());
        yield return N(new MayExitReply(false));
        yield return N(new EnqueueJob(new JobRequest { Kind = JobKind.Compress, Inputs = [text], Output = text, Profile = text, Password = text, Name = text }));
        yield return N(new EnqueueReply(job.Id));
        yield return N(new ControlJob(JobAction.Pause, job.Id));
        yield return N(new JobLogRequest(job.Id, 0));
        yield return N(new JobLogReply([text], true));
        yield return N(new ApplySettings(new SettingsChange(settings, [text])));
        yield return N(new ApplySettingsReply(false, [text]));
        yield return N(new RepairExplorer());
        yield return N(new LoadRules());
        yield return N(new RulesText(text));
        yield return N(new SaveRules(text));
        yield return N(new SaveClusterKey(text));
        yield return N(new RevealClusterKey());
        yield return N(new ClusterKeyReply(text));
        yield return N(new FindWorkers());
        yield return N(new StagingDecision(text, true));
        yield return N(new CachedPasswordRequest(text));
        yield return N(new CachedPasswordReply(text));
        yield return N(new RememberPassword(text, text));
        yield return N(new ForgetPassword(text));
        yield return N(new NotifyRequest(NotifyKind.Warning, text, text, text));
        yield return N(new FingerprintRequest());
        yield return N(new EncodersRequest());
        yield return N(new EncodersReply(text));
        yield return N(new SelfTestRequest(text, text));
        yield return N(new TextReply(text));
        yield return N(new ExitAppRequest(true));
        yield return N(new MayExitRequest());
        yield return N(new WindowLog([entry]));
    }
}
