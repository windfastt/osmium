using System.Diagnostics;
using System.Globalization;
using Osmium.Core.Codecs.Native;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Tests;

/// <summary>
/// The encoder choice of the app: the setting and the crash marker choose the built-in encoders when the first job
/// starts, the marker exists exactly while a native encode runs, and a crash is reported once, in the first job's
/// warnings. The process's real choice is never touched: every case passes its own configure step.
/// </summary>
[Collection("Encoder choice")]
public sealed class EncoderChoiceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = TestFolder.Create("osm-encoders-");
    private readonly List<(EncoderMode Mode, string Reason)> _configured = [];

    public EncoderChoiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        NativeEncoders.NativeEncodeRunning = null;
        TestFolder.Delete(_dir);
    }

    private string Marker => Path.Combine(_dir, "local", "encoding.state");

    private EncoderChoice Choice(Func<int, long, bool>? alive = null, bool decided = false) =>
        new(Marker, () => decided, (mode, reason) => _configured.Add((mode, reason)), alive ?? ((_, _) => false));

    private void WriteMarker(int pid, long started)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Marker)!);
        File.WriteAllText(Marker, string.Create(CultureInfo.InvariantCulture, $"{pid}\n{started}\nnative encode running\n"));
    }

    [Fact]
    public void AMarkerLeftByAProcessThatIsGoneChoosesTheBuiltInEncodersOnce()
    {
        WriteMarker(12345, 638_000_000_000_000_000);
        string? notice = Choice().Apply(builtInEncodersOnly: false);
        Assert.Equal(EncoderChoice.CrashNotice, notice);
        Assert.Equal([(EncoderMode.Managed, EncoderChoice.CrashReason)], _configured);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void AMarkerOfARunningProcessStaysAndChoosesNothing()
    {
        using var self = Process.GetCurrentProcess();
        WriteMarker(Environment.ProcessId, self.StartTime.ToUniversalTime().Ticks);
        Assert.Null(new EncoderChoice(Marker, () => false, (m, r) => _configured.Add((m, r))).Apply(builtInEncodersOnly: false));
        Assert.Empty(_configured);
        Assert.True(File.Exists(Marker));
    }

    [Fact]
    public void AMarkerNotAsOsmiumWritesItCountsAsACrash()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Marker)!);
        File.WriteAllText(Marker, "garbage");
        Assert.Equal(EncoderChoice.CrashNotice, Choice().Apply(builtInEncodersOnly: false));
        Assert.False(File.Exists(Marker));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void TheSettingChoosesTheBuiltInEncoders(bool setting, bool managed)
    {
        Assert.Null(Choice().Apply(setting));
        if (managed) Assert.Equal([(EncoderMode.Managed, EncoderChoice.SettingReason)], _configured);
        else Assert.Empty(_configured);
    }

    [Fact]
    public void NothingIsChosenOnceTheEncodersAreFixed()
    {
        WriteMarker(12345, 1);
        Choice(decided: true).Apply(builtInEncodersOnly: true);
        Assert.Empty(_configured);
    }

    [Fact]
    public void TheMarkerExistsExactlyWhileANativeEncodeRuns()
    {
        Choice().Apply(builtInEncodersOnly: false);
        Assert.False(File.Exists(Marker));
        NativeEncoders.NativeEncodeRunning!(true);
        string[] lines = File.ReadAllLines(Marker);
        Assert.Equal(Environment.ProcessId.ToString(CultureInfo.InvariantCulture), lines[0]);
        // The marker of this running process is not taken for a crash.
        Assert.False(new EncoderChoice(Marker, () => false, (_, _) => { }).LeftByACrash());
        NativeEncoders.NativeEncodeRunning!(false);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task TheFirstJobChoosesBeforeAnythingElseAndShowsTheCrashOnce()
    {
        WriteMarker(12345, 1);
        var s = new OsmiumSettings();
        var order = new List<string>();
        var choice = new EncoderChoice(Marker, () => false, (m, r) => { _configured.Add((m, r)); order.Add("configure"); }, (_, _) => false);
        using var jm = new JobManager(() => s, () => new Osmium.Core.Planning.RuleSet(), encoders: choice);
        jm.FirstJobStarting += () => order.Add("first job");
        await Task.Delay(200, Ct);
        Assert.Empty(order);   // nothing is chosen when the manager (the app) starts

        string missing = Path.Combine(_dir, "none.osa");
        var logs = new List<IReadOnlyList<string>>();
        for (int i = 0; i < 2; i++)
        {
            var done = new TaskCompletionSource<JobSnapshot>();
            jm.JobFinished += j => done.TrySetResult(j);
            jm.Enqueue(new JobRequest { Kind = JobKind.Test, Inputs = [missing] });
            logs.Add((await done.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct)).Log);
        }
        Assert.Equal(["configure", "first job"], order);
        Assert.Contains("warning: " + EncoderChoice.CrashNotice, logs[0]);
        Assert.DoesNotContain("warning: " + EncoderChoice.CrashNotice, logs[1]);
    }

    [Fact]
    public async Task ACallWhileTheChoiceIsBeingMadeReturnsOnlyOnceItIsMade()
    {
        var s = new OsmiumSettings();
        s.Compression.BuiltInEncodersOnly = true;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var order = new List<string>();
        var choice = new EncoderChoice(Marker, () => false, (m, r) =>
        {
            entered.Set();
            release.Wait(Ct);
            lock (order) { _configured.Add((m, r)); order.Add("configured"); }
        }, (_, _) => false);
        using var jm = new JobManager(() => s, () => new Osmium.Core.Planning.RuleSet(), encoders: choice);

        var first = Task.Run(jm.ChooseEncoders, Ct);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(30), Ct));   // the first call is inside the choice
        var second = Task.Run(() => { jm.ChooseEncoders(); lock (order) order.Add("second returned"); }, Ct);
        // The second call has had every chance to return; it must still be waiting for the first.
        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(300, Ct)));
        release.Set();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(["configured", "second returned"], order);
        Assert.Equal([(EncoderMode.Managed, EncoderChoice.SettingReason)], _configured);
        jm.ChooseEncoders();   // later calls choose nothing again
        Assert.Single(_configured);
    }
}

[CollectionDefinition("Encoder choice", DisableParallelization = true)]
public sealed class EncoderChoiceCollection;
