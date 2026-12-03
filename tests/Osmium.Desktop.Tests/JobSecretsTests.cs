using Osmium.Core.Planning;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Tray;

namespace Osmium.Desktop.Tests;

/// <summary>Passwords leave jobs early: finished, failed and canceled jobs hold none, and none reaches a log line, an
/// error, the history or a balloon. Real encrypted archives (cheap keys in this test assembly).</summary>
public sealed class JobSecretsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "osm-secrets-" + Guid.NewGuid().ToString("N")[..8]);
    private const string Right = "violet anchor meadow quartz", Wrong = "violet anchor meadow quart";

    public JobSecretsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "in"));
        File.WriteAllText(Path.Combine(_root, "in", "a.txt"), string.Concat(Enumerable.Repeat("secret contents ", 400)));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static async Task<JobSnapshot> Run(JobManager jm, JobRequest r)
    {
        var done = new TaskCompletionSource<JobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid id = Guid.Empty;
        jm.JobFinished += j => { if (j.Id == id) done.TrySetResult(j); };
        id = jm.Enqueue(r);
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(120), Ct);
    }

    private static void AssertNoSecret(JobManager jm, JobSnapshot j, string history)
    {
        foreach (var secret in new[] { Right, Wrong })
        {
            Assert.DoesNotContain(jm.GetLog(j.Id), l => l.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(secret, j.Error ?? "", StringComparison.Ordinal);
            var (title, body, _) = TrayText.Completion(j);
            Assert.DoesNotContain(secret, title + body, StringComparison.Ordinal);
            if (File.Exists(history)) Assert.DoesNotContain(secret, File.ReadAllText(history), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AWrongPasswordThenTheRightOneExtractsAndNothingKeepsEither()
    {
        string history = Path.Combine(_root, "history.json");
        var s = new OsmiumSettings();
        s.Compression.Profile = ProfileName.Fast;
        using var jm = new JobManager(() => s, () => new RuleSet(), history);
        string archive = Path.Combine(_root, "secret.osa");
        var compress = new JobRequest { Kind = JobKind.Compress, Inputs = [Path.Combine(_root, "in")], Output = archive, Password = Right };
        var made = await Run(jm, compress);
        Assert.Equal(JobState.Completed, made.State);
        Assert.Null(compress.Password);
        AssertNoSecret(jm, made, history);

        var answers = new Queue<string>([Wrong, Right]);
        int rejected = 0;
        jm.PasswordPrompt = _ => answers.Dequeue();
        jm.PasswordRejected = _ => rejected++;
        var extract = new JobRequest { Kind = JobKind.Extract, Inputs = [archive], Output = Path.Combine(_root, "out") };
        var j = await Run(jm, extract);
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal(1, rejected);
        Assert.Equal(File.ReadAllText(Path.Combine(_root, "in", "a.txt")), File.ReadAllText(Path.Combine(_root, "out", "in", "a.txt")));
        AssertNoSecret(jm, j, history);
    }

    [Fact]
    public async Task FailedAndCanceledJobsHoldNoPassword()
    {
        string history = Path.Combine(_root, "history.json");
        using var jm = new JobManager(() => new OsmiumSettings(), () => new RuleSet(), history);
        var zip = new JobRequest { Kind = JobKind.Compress, Inputs = [Path.Combine(_root, "in")], Output = Path.Combine(_root, "x.zip"), Password = Right };
        var failed = await Run(jm, zip);
        Assert.Equal(JobState.Failed, failed.State);
        Assert.Null(zip.Password);
        AssertNoSecret(jm, failed, history);

        jm.PauseAll();
        var queued = new JobRequest { Kind = JobKind.Compress, Inputs = [Path.Combine(_root, "in")], Output = Path.Combine(_root, "y.osa"), Password = Right };
        var id = jm.Enqueue(queued);
        jm.Cancel(id);
        jm.ResumeAll();
        for (int i = 0; i < 200 && jm.Snapshot().Single(x => x.Id == id).IsActive; i++) await Task.Delay(10, Ct);
        Assert.Equal(JobState.Canceled, jm.Snapshot().Single(x => x.Id == id).State);
        Assert.Null(queued.Password);
        jm.ClearFinished();
        Assert.DoesNotContain(Right, File.ReadAllText(history), StringComparison.Ordinal);
    }
}
