using Osmium.Core.Archives;
using Osmium.Core.Archives.Foreign;
using Osmium.Core.Container;

namespace Osmium.Core.Tests.Foreign;

/// <summary>What the progress of a foreign archive's Extract and Test reports.</summary>
public class ForeignProgressTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Reports on the calling thread, in order.</summary>
    private sealed class Recorder : IProgress<ExtractProgress>
    {
        public List<ExtractProgress> Seen { get; } = [];
        public void Report(ExtractProgress value) => Seen.Add(value);
    }

    [Fact]
    public void AnEmptySelectionReportsZeroOfZero()
    {
        using var t = new TempDir();
        string path = ForeignData.Write(t, "a.tar", ForeignData.Tar([("a.txt", ForeignData.Text(200_000)), ("b.txt", ForeignData.Text(100_000, 2))]));
        using var s = ArchiveSources.Open(path, null, Ct);
        var rec = new Recorder();
        s.Test(_ => false, rec, Ct);
        Assert.NotEmpty(rec.Seen);
        Assert.All(rec.Seen, p => Assert.Equal((0L, 0L, 0, 0), (p.BytesDone, p.BytesTotal, p.FilesDone, p.FilesTotal)));
    }

    [Fact]
    public void ThePasswordCheckIsItsOwnPhaseAndKeepsTheTotal()
    {
        var rec = new Recorder();
        var r = new ProgressReporter(rec, 1000, 2, () => 0);
        r.PasswordCheck(true);
        Thread.Sleep(150); // past the 100 ms between reports
        r.Checking(50, 500);
        r.PasswordCheck(false);
        Assert.All(rec.Seen, p => Assert.Equal((0L, 1000L, 0, 2), (p.BytesDone, p.BytesTotal, p.FilesDone, p.FilesTotal)));
        var checking = rec.Seen.Where(p => p.CheckingPassword).ToList();
        Assert.Equal(2, checking.Count);
        Assert.Equal((50L, 500L), (checking[^1].CheckDone, checking[^1].CheckTotal));
        Assert.False(rec.Seen[^1].CheckingPassword);
    }
}
