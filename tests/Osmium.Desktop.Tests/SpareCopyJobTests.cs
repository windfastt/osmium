using Osmium.Core.Container;
using Osmium.Core.Planning;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Tests;

/// <summary>Settings → Compression → Spare copy of the file list decides whether a compress job's .osa gets one.</summary>
public sealed class SpareCopyJobTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = TestFolder.Create("osm-spare-jobs-");

    public void Dispose() => TestFolder.Delete(_root);

    /// <summary>A folder with one file of <paramref name="bytes"/> bytes that does not compress.</summary>
    private string Input(int bytes)
    {
        string dir = Path.Combine(_root, "in");
        Directory.CreateDirectory(dir);
        var data = new byte[bytes];
        new Random(15).NextBytes(data);
        File.WriteAllBytes(Path.Combine(dir, "data.bin"), data);
        return dir;
    }

    private async Task<JobSnapshot> Compress(SpareCopySetting spare, string input, string? origin = null)
    {
        var s = new OsmiumSettings();
        s.Compression.Profile = ProfileName.Store;
        s.Performance.Threads = 2;
        s.Compression.SpareCopies = spare;
        using var jm = new JobManager(() => s, () => new RuleSet());
        var done = new TaskCompletionSource<JobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        jm.JobFinished += j => done.TrySetResult(j);
        jm.Enqueue(new JobRequest { Kind = JobKind.Compress, Inputs = [input], Output = Path.Combine(_root, "out.osa"), Origin = origin });
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(120), Ct);
    }

    private static SpareCopyStatus SpareCopiesOf(string path)
    {
        using var r = OsaReader.Open(path);
        return r.SpareCopyStatus;
    }

    [Theory]
    // A small archive: Automatic leaves the copy out, Always adds it.
    [InlineData(SpareCopySetting.Automatic, 64 << 10, SpareCopyStatus.None)]
    [InlineData(SpareCopySetting.Always, 64 << 10, SpareCopyStatus.Present)]
    // 2 MiB of data: Automatic adds the copy, Never leaves it out.
    [InlineData(SpareCopySetting.Automatic, 2 << 20, SpareCopyStatus.Present)]
    [InlineData(SpareCopySetting.Never, 2 << 20, SpareCopyStatus.None)]
    public async Task AJobWritesTheSpareCopyTheSettingAsksFor(SpareCopySetting spare, int bytes, SpareCopyStatus expected)
    {
        var job = await Compress(spare, Input(bytes));
        Assert.True(job.State == JobState.Completed, job.Error);
        Assert.Equal(expected, SpareCopiesOf(job.Output!));
    }

    [Theory]
    [InlineData(SpareCopySetting.Always, SpareCopyStatus.Present)]
    [InlineData(SpareCopySetting.Never, SpareCopyStatus.None)]
    public async Task AWatchFolderJobFollowsTheSettingToo(SpareCopySetting spare, SpareCopyStatus expected)
    {
        var job = await Compress(spare, Input(spare == SpareCopySetting.Never ? 2 << 20 : 64 << 10), origin: "watch");
        Assert.True(job.State == JobState.Completed, job.Error);
        Assert.Equal(expected, SpareCopiesOf(job.Output!));
    }
}
