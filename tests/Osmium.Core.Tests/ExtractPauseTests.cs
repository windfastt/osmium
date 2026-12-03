using Osmium.Core.Archives;
using Osmium.Core.Container;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using Osmium.Core.Tests.Foreign;

namespace Osmium.Core.Tests;

/// <summary>A paused extraction stops writing until it is resumed, for .osa and the other formats.</summary>
public class ExtractPauseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (string Name, byte[] Data)[] Files() =>
        [.. Enumerable.Range(0, 8).Select(i => ($"f{i}.txt", ForeignData.Text(1 << 20, i + 1)))];

    private static async Task<string> BuildOsa(TempDir t)
    {
        string input = t.Sub("in");
        Directory.CreateDirectory(input);
        foreach (var (name, data) in Files()) File.WriteAllBytes(Path.Combine(input, name), data);
        var plan = await new Planner(new PlanOptions { Profile = Profile.ByName("fast"), BlockCap = 1 << 20, MemoryBudget = 1L << 30 })
            .BuildAsync(Scanner.Scan([input], ct: Ct), Ct);
        return (await ArchiveBuilder.BuildAsync(plan, new BuildOptions { OutputPath = t.Sub("a.osa"), MemoryBudget = 1L << 30 }, Ct)).Path;
    }

    private static int Written(string dir) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir, "*.txt", SearchOption.AllDirectories).Length : 0;

    /// <summary>Pauses at the first finished file, checks that nothing more is written while paused, then resumes.</summary>
    private static void PausesAndResumes(string archive, string dest)
    {
        var gate = new PauseGate();
        using var paused = new ManualResetEventSlim();
        var progress = new SyncReports(p =>
        {
            if (p.FilesDone >= 1 && !paused.IsSet)
            {
                gate.Pause();
                paused.Set();
            }
        });
        using var s = ArchiveSources.Open(archive, null, Ct);
        var task = Task.Run(() => s.Extract(dest, new ArchiveExtractRequest { Gate = gate }, progress, Ct), Ct);
        Assert.True(paused.Wait(TimeSpan.FromSeconds(30), Ct), "no file finished");
        Thread.Sleep(300); // work already past its last checkpoint finishes
        int atPause = Written(dest);
        Thread.Sleep(700);
        Assert.False(task.IsCompleted, "the extraction finished while paused");
        Assert.Equal(atPause, Written(dest));
        Assert.True(atPause < Files().Length);
        gate.Resume();
        Assert.True(task.Wait(TimeSpan.FromSeconds(60), Ct));
        Assert.Equal(Files().Length, task.Result.FilesOk);
        foreach (var (name, data) in Files())
            Assert.Equal(data, File.ReadAllBytes(Directory.GetFiles(dest, name, SearchOption.AllDirectories).Single()));
    }

    [Fact]
    public async Task APausedOsaExtractionStopsWriting()
    {
        using var t = new TempDir();
        PausesAndResumes(await BuildOsa(t), t.Sub("out"));
    }

    [Fact]
    public void APausedZipExtractionStopsWriting()
    {
        using var t = new TempDir();
        PausesAndResumes(ForeignData.Write(t, "a.zip", ForeignData.Zip(Files())), t.Sub("out"));
    }

    private sealed class SyncReports(Action<ExtractProgress> on) : IProgress<ExtractProgress>
    {
        public void Report(ExtractProgress value) => on(value);
    }
}
