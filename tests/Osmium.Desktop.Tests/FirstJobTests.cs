using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Tests;

/// <summary>
/// The tray host creates its job manager at start and logs the engine fingerprint, which chooses the encoders for the
/// process, only from FirstJobStarting. Starting (creating the manager) must therefore not raise it; the first job
/// raises it once, and later jobs never again.
/// </summary>
public sealed class FirstJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheFirstJobAndNotTheStartRaisesFirstJobStarting()
    {
        var s = new OsmiumSettings();
        using var jm = new JobManager(() => s, () => new Osmium.Core.Planning.RuleSet());
        int raised = 0;
        jm.FirstJobStarting += () => Interlocked.Increment(ref raised);
        await Task.Delay(300, Ct);
        Assert.Equal(0, raised);

        string missing = Path.Combine(Path.GetTempPath(), "osm-first-job-" + Guid.NewGuid().ToString("N"), "none.osa");
        for (int i = 0; i < 2; i++)
        {
            var done = new TaskCompletionSource<JobSnapshot>();
            jm.JobFinished += j => done.TrySetResult(j);
            jm.Enqueue(new JobRequest { Kind = JobKind.Test, Inputs = [missing] });
            await done.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            Assert.Equal(1, raised);
        }
    }
}
