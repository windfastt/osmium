using Avalonia.Threading;
using Osmium.Core.Planning;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Ui.Host;

namespace Osmium.Ui.Tests.Compress;

/// <summary>
/// The tray's side of an in-memory link with a real job manager behind it: it queues the jobs the window sends,
/// answers the rules and log requests, and pushes each job's changes. Enough for the pages' own tests.
/// </summary>
internal sealed class FakeTray : IDisposable
{
    private readonly InMemoryLinkTransport _tray;
    private long _next = 1000;

    public HostLink Host { get; }
    public JobManager Jobs { get; }
    public OsmiumSettings Settings { get; } = new();
    public List<JobRequest> Queued { get; } = [];

    public FakeTray(Action<OsmiumSettings>? configure = null)
    {
        configure?.Invoke(Settings);
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        _tray = tray;
        Host = HostLink.Connect(window);
        Host.SettingsValue = Settings.Clone();
        Jobs = new JobManager(() => Settings, () => new RuleSet());
        Jobs.JobFinished += j => _ = Send(new JobChanged(Jobs.Snapshot().Single(s => s.Id == j.Id)));
        _ = LoopAsync();
    }

    private Task Send(LinkMessage m, long? replyTo = null) =>
        _tray.SendAsync(m with { Id = Interlocked.Increment(ref _next), ReplyTo = replyTo });

    private async Task LoopAsync()
    {
        while (await _tray.ReceiveAsync() is { } m)
        {
            switch (m)
            {
                case EnqueueJob e:
                    // A copy is kept to look at; the job drops the password from the request it runs.
                    Queued.Add(new JobRequest { Kind = e.Request.Kind, Inputs = e.Request.Inputs, Output = e.Request.Output, Password = e.Request.Password, Profile = e.Request.Profile });
                    var id = Jobs.Enqueue(e.Request);
                    await Send(new EnqueueReply(id), m.Id);
                    await Send(new JobChanged(Jobs.Snapshot().Single(s => s.Id == id)));
                    break;
                case LoadRules: await Send(new RulesText(new RuleSet().ToJson()), m.Id); break;
                case JobLogRequest l: await Send(new JobLogReply(Jobs.GetLog(l.Job), true), m.Id); break;
                case ControlJob: break;
                default: if (m.Id > 0) await Send(new Done(), m.Id); break;
            }
        }
    }

    /// <summary>Pumps the UI thread until <paramref name="done"/> holds (at most <paramref name="seconds"/>).</summary>
    public static void Until(Func<bool> done, int seconds = 60)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
    }

    public void Dispose()
    {
        Jobs.Dispose();
        _ = _tray.DisposeAsync();
    }
}
