using System.IO.Compression;
using System.Security.Cryptography;
using Osmium.Core.Archives;
using Osmium.Core.Planning;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Tray;

namespace Osmium.Desktop.Tests;

/// <summary>Extract, test and compress jobs through the archive contract, with fake sources where a real archive cannot
/// show the case: passwords, limits, free space, the second pass, replaced files, Extract here, the watchdog, progress
/// with an unknown total, ZIP jobs and what jobs left out.</summary>
public sealed class JobArchiveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private readonly string _root = TestFolder.Create("osm-jobarchive-");
    private readonly string _out;
    private readonly FakeBin _bin = new();

    public JobArchiveTests()
    {
        _out = Path.Combine(_root, "out");
        Directory.CreateDirectory(_out);
    }

    public void Dispose()
    {
        TestFolder.Delete(_root);
        TestFolder.Delete(_bin.Folder);
    }

    private JobManager Manager(FakeArchive? fake = null, OsmiumSettings? s = null, string? history = null)
    {
        s ??= new OsmiumSettings();
        var jm = new JobManager(() => s, () => new RuleSet(), history, _bin);
        if (fake is not null) jm.OpenSource = fake.Open;
        jm.StagingFile = () => Path.Combine(_root, "local", "staging.json");
        jm.VolumeSpace = _ => (1L << 40, 1L << 41);
        return jm;
    }

    private static async Task<JobSnapshot> Run(JobManager jm, JobRequest r)
    {
        var done = new TaskCompletionSource<JobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid id = Guid.Empty;
        jm.JobFinished += j => { if (j.Id == id) done.TrySetResult(j); };
        id = jm.Enqueue(r);
        return await done.Task.WaitAsync(Timeout, Ct);
    }

    private FakeArchive Fake(params FakeEntry[] entries) => new() { Path = Path.Combine(_root, "photos.zip"), Entries = [.. entries] };

    private JobRequest ExtractTo(FakeArchive a, string? output = null) =>
        new() { Kind = JobKind.Extract, Inputs = [a.Path], Output = output ?? _out };

    // ------------------------------------------------------------------ passwords

    [Fact]
    public async Task AWrongPasswordIsAskedAgainAndTheRightOneExtracts()
    {
        var a = new FakeArchive { Path = Path.Combine(_root, "secret.zip"), Password = "right horse", Entries = [new("a.txt", "a")] };
        using var jm = Manager(a);
        var answers = new Queue<string>(["wrong horse", "right horse"]);
        var rejected = new List<string>();
        jm.PasswordPrompt = _ => answers.Dequeue();
        jm.PasswordRejected = rejected.Add;
        var j = await Run(jm, ExtractTo(a));
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal([a.Path], rejected);
        Assert.Equal(2, a.Opens.Count); // a fresh source after the wrong password
        Assert.True(File.Exists(Path.Combine(_out, "a.txt")));
        Assert.DoesNotContain(jm.GetLog(j.Id), l => l.Contains("horse", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThreeWrongPasswordsFailTheJobWithThreeOpens()
    {
        var a = new FakeArchive { Path = Path.Combine(_root, "secret.zip"), Password = "right", Entries = [new("a.txt", "a")] };
        using var jm = Manager(a);
        int asked = 0;
        jm.PasswordPrompt = _ => { asked++; return "wrong" + asked; };
        var j = await Run(jm, ExtractTo(a));
        Assert.Equal(JobState.Failed, j.State);
        Assert.Equal("Wrong password.", j.Error);
        Assert.Equal(3, a.Opens.Count);
        Assert.Equal(3, asked);
        Assert.Empty(Directory.GetFileSystemEntries(_out));
    }

    [Fact]
    public async Task TheRequestsPasswordIsTriedFirstAndThenTheUserIsAsked()
    {
        var a = new FakeArchive { Path = Path.Combine(_root, "secret.zip"), Password = "right", Entries = [new("a.txt", "a")] };
        using var jm = Manager(a);
        var prompts = 0;
        jm.PasswordPrompt = _ => { prompts++; return "right"; };
        var r = ExtractTo(a);
        r.Password = "stale";
        var j = await Run(jm, r);
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal(1, prompts);
        Assert.Null(r.Password);
    }

    [Fact]
    public async Task ACancelledPromptCancelsTheJobAndWritesNothing()
    {
        var a = new FakeArchive { Path = Path.Combine(_root, "secret.zip"), Password = "right", Entries = [new("a.txt", "a")] };
        using var jm = Manager(a);
        jm.PasswordPrompt = _ => null;
        var j = await Run(jm, ExtractTo(a));
        Assert.Equal(JobState.Canceled, j.State);
        Assert.Empty(Directory.GetFileSystemEntries(_out));
    }

    // ------------------------------------------------------------------ limits and free space

    [Fact]
    public async Task ADeclaredBombIsAskedAboutBeforeAnythingIsWritten()
    {
        var a = Fake(new FakeEntry("a.txt", "a"), new FakeEntry("big.bin", "b", DeclaredSize: 2L << 30));
        a = new FakeArchive { Path = a.Path, Entries = a.Entries, FileLength = 100 };
        using var jm = Manager(a);
        (string, double, long)? asked = null;
        jm.ConfirmLargeExpansion = (p, f, b) => { asked = (p, f, b); return false; };
        var j = await Run(jm, ExtractTo(a));
        Assert.Equal(JobState.Canceled, j.State);
        Assert.StartsWith("Stopped: this archive expands to more than ", j.Error, StringComparison.Ordinal);
        Assert.Equal(a.Path, asked!.Value.Item1);
        Assert.Empty(Directory.GetFileSystemEntries(_out));
    }

    [Fact]
    public async Task TooLittleFreeSpaceFailsBeforeWritingWithBothNumbers()
    {
        var a = Fake(new FakeEntry("a.txt", new string('a', 100), DeclaredSize: 5L << 30));
        using var jm = Manager(a);
        jm.VolumeSpace = _ => (3L << 30, 100L << 30);
        jm.ConfirmLargeExpansion = (_, _, _) => true;
        var j = await Run(jm, ExtractTo(a));
        Assert.Equal(JobState.Failed, j.State);
        Assert.Contains("needs 5.00 GB", j.Error, StringComparison.Ordinal);
        Assert.Contains("can be used", j.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_out));
    }

    [Fact]
    public async Task ALyingBombStopsAndKeepsWhatWasWrittenWhenTheAnswerIsNo()
    {
        var a = Fake(new FakeEntry("a.txt", "a"), new FakeEntry("bomb.bin", "bomb", Bomb: true), new FakeEntry("b.txt", "b"));
        using var jm = Manager(a);
        jm.ConfirmLargeExpansion = (_, _, _) => false;
        var j = await Run(jm, ExtractTo(a));
        Assert.Equal(JobState.Canceled, j.State);
        Assert.True(File.Exists(Path.Combine(_out, "a.txt")));
        Assert.Contains(jm.GetLog(j.Id), l => l.StartsWith("already extracted: ", StringComparison.Ordinal) && l.EndsWith("a.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSecondPassInRenameModeWritesOnlyWhatTheFirstDidNot()
    {
        File.WriteAllText(Path.Combine(_out, "b.txt"), "old b");
        var a = Fake(new FakeEntry("a.txt", "a"), new FakeEntry("bomb.bin", "bomb", Bomb: true), new FakeEntry("b.txt", "new b"));
        using var jm = Manager(a);
        jm.ConfirmLargeExpansion = (_, _, _) => true;
        var j = await Run(jm, ExtractTo(a));
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal("old b", File.ReadAllText(Path.Combine(_out, "b.txt")));
        Assert.Equal("new b", File.ReadAllText(Path.Combine(_out, "b (2).txt")));
        Assert.Equal("a", File.ReadAllText(Path.Combine(_out, "a.txt")));
        Assert.False(File.Exists(Path.Combine(_out, "a (2).txt"))); // never written twice
        Assert.Equal(0, j.LeftOut);
        Assert.Equal("Done", TrayText.FinishedStatus(j));
        Assert.Contains(jm.GetLog(j.Id), l => l.StartsWith("continuing: 1 files already extracted are kept", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATestThatCouldNotCheckAFileWithinTheMemoryLimitDoesNotCallItDamaged()
    {
        var a = new FakeArchive { Path = Path.Combine(_root, "big.osa"), Entries = [new("a.txt", "a"), new("big.bin", "b")], NotChecked = 1 };
        using var jm = Manager(a);
        var j = await Run(jm, new JobRequest { Kind = JobKind.Test, Inputs = [a.Path] });
        Assert.Equal(JobState.Failed, j.State);
        Assert.Contains("could not be checked within the memory limit", j.Error);
        Assert.Contains("none was found damaged", j.Error);
        Assert.DoesNotContain("failed verification", j.Error);
    }

    [Fact]
    public async Task ATestWithAFileNeedingANewerOsmiumAndAFileNotCheckedNamesBothAndClaimsNothingVerified()
    {
        var a = new FakeArchive
        {
            Path = Path.Combine(_root, "mixed.osa"), Entries = [new("a.txt", "a"), new("big.bin", "b"), new("new.bin", "c")],
            NotChecked = 1, NeedNewerVersion = 1,
        };
        using var jm = Manager(a);
        var j = await Run(jm, new JobRequest { Kind = JobKind.Test, Inputs = [a.Path] });
        Assert.Equal(JobState.Failed, j.State);
        Assert.Contains("need a newer version of Osmium", j.Error);
        Assert.Contains("1 could not be checked within the memory limit", j.Error);
        Assert.DoesNotContain("every other file verified", j.Error);
        Assert.DoesNotContain("failed verification", j.Error);
    }

    [Fact]
    public async Task ATestJobsExtractAnywayOpensAgainWithTheLimitLifted()
    {
        var a = Fake(new FakeEntry("bomb.bin", "bomb", Bomb: true));
        using var jm = Manager(a);
        jm.ConfirmLargeExpansion = (_, _, _) => true;
        var j = await Run(jm, new JobRequest { Kind = JobKind.Test, Inputs = [a.Path] });
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal(2, a.Opens.Count);
        Assert.True(a.Opens[1].Limits.AllowLargeExpansion);
    }

    // ------------------------------------------------------------------ replaced files

    [Fact]
    public async Task AReplacedFileGoesToTheRecycleBin()
    {
        File.WriteAllText(Path.Combine(_out, "a.txt"), "old");
        var a = Fake(new FakeEntry("a.txt", "new"));
        using var jm = Manager(a);
        var r = ExtractTo(a);
        r.Overwrite = true;
        var j = await Run(jm, r);
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal("new", File.ReadAllText(Path.Combine(_out, "a.txt")));
        Assert.Equal([Path.Combine(_out, "a.txt")], _bin.Taken);
        Assert.Contains(jm.GetLog(j.Id), l => l.StartsWith("replaced, the old file is in the Recycle Bin: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARefusedMoveKeepsTheOldFileAndFailsOnlyThatFile()
    {
        File.WriteAllText(Path.Combine(_out, "a.txt"), "old");
        _bin.Refuse = true;
        var a = Fake(new FakeEntry("a.txt", "new"), new FakeEntry("b.txt", "b"));
        using var jm = Manager(a);
        var r = ExtractTo(a);
        r.Overwrite = true;
        var j = await Run(jm, r);
        Assert.Equal("old", File.ReadAllText(Path.Combine(_out, "a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(_out, "b.txt")));
        Assert.Equal(JobState.Failed, j.State);
        Assert.Equal(1, j.LeftOut);
    }

    // ------------------------------------------------------------------ Extract here

    [Fact]
    public async Task ExtractHereMovesOneTopLevelFolderUp()
    {
        var a = Fake(new FakeEntry("photos/1.jpg", "1"), new FakeEntry("photos/2.jpg", "2"));
        using var jm = Manager(a);
        var r = ExtractTo(a);
        r.SmartFolder = true;
        var j = await Run(jm, r);
        Assert.Equal(JobState.Completed, j.State);
        Assert.True(File.Exists(Path.Combine(_out, "photos", "1.jpg")));
        Assert.Equal(["photos"], Directory.GetFileSystemEntries(_out).Select(Path.GetFileName));
        Assert.Empty(new StagingRecords(Path.Combine(_root, "local", "staging.json")).Pending());
    }

    [Fact]
    public async Task ExtractHereNeverScattersSeveralItemsOrMergesIntoAFolder()
    {
        Directory.CreateDirectory(Path.Combine(_out, "photos"));
        var a = Fake(new FakeEntry("1.jpg", "1"), new FakeEntry("2.jpg", "2"));
        using var jm = Manager(a);
        var r = ExtractTo(a);
        r.SmartFolder = true;
        var j = await Run(jm, r);
        Assert.Equal(JobState.Completed, j.State);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_out, "photos")));
        Assert.True(File.Exists(Path.Combine(_out, "photos (2)", "1.jpg")));
        Assert.Equal(Path.GetFullPath(Path.Combine(_out, "photos (2)")), Path.GetFullPath(j.Output!));
    }

    [Fact]
    public async Task ExtractHereStoppedMidwayStillShowsWhatItWrote()
    {
        var a = Fake(new FakeEntry("a.txt", "a"), new FakeEntry("bomb.bin", "bomb", Bomb: true), new FakeEntry("b.txt", "b"));
        using var jm = Manager(a);
        jm.ConfirmLargeExpansion = (_, _, _) => false;
        var r = ExtractTo(a);
        r.SmartFolder = true;
        var j = await Run(jm, r);
        Assert.Equal(JobState.Canceled, j.State);
        Assert.True(File.Exists(Path.Combine(_out, "a.txt"))); // one top-level item: moved up
        Assert.DoesNotContain(Directory.GetDirectories(_out), d => Path.GetFileName(d).StartsWith(ExtractTarget.StagingPrefix, StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ outcome and progress

    [Fact]
    public async Task ProgressWithAnUnknownTotalStaysAtZeroUntilTheEnd()
    {
        using var hold = new ManualResetEventSlim();
        var a = new FakeArchive { Path = Path.Combine(_root, "x.tar.gz"), Streamed = true, HoldUnknownTotal = hold, Entries = [new("a", "a")] };
        using var jm = Manager(a);
        var done = new TaskCompletionSource<JobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        jm.JobFinished += j => done.TrySetResult(j);
        var id = jm.Enqueue(new JobRequest { Kind = JobKind.Test, Inputs = [a.Path] });
        JobSnapshot? running = null;
        for (int i = 0; i < 500 && running is null; i++)
        {
            var s = jm.Snapshot().Single(x => x.Id == id);
            if (s.BytesIn > 0) running = s; else await Task.Delay(10, Ct);
        }
        Assert.NotNull(running);
        Assert.Equal(0, running.Fraction);
        Assert.Equal(0, running.BytesTotal);
        Assert.Null(running.Eta);
        Assert.Contains("files so far", running.Detail, StringComparison.Ordinal);
        hold.Set();
        var end = await done.Task.WaitAsync(Timeout, Ct);
        Assert.Equal(1, end.Fraction);
    }

    [Fact]
    public async Task AJobThatIgnoresCancellationIsGivenUpAndTheQueueMovesOn()
    {
        using var hang = new ManualResetEventSlim();
        var stuck = new FakeArchive { Path = Path.Combine(_root, "stuck.zip"), Hang = hang, Entries = [new("a", "a")] };
        var fine = Fake(new FakeEntry("b.txt", "b"));
        using var jm = Manager(stuck);
        jm.WatchdogTimeout = TimeSpan.FromMilliseconds(200);
        jm.OpenSource = (p, o, c) => p == stuck.Path ? stuck.Open(p, o, c) : fine.Open(p, o, c);
        var finished = new List<JobSnapshot>();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        jm.JobFinished += j => { lock (finished) finished.Add(j); if (finished.Count == 2) second.TrySetResult(); };
        var first = jm.Enqueue(new JobRequest { Kind = JobKind.Test, Inputs = [stuck.Path] });
        jm.Enqueue(ExtractTo(fine));
        while (jm.Snapshot().Single(j => j.Id == first).State != JobState.Running) await Task.Delay(10, Ct);
        jm.Cancel(first);
        await second.Task.WaitAsync(Timeout, Ct);
        hang.Set();
        Assert.Equal(JobState.Failed, finished[0].State);
        Assert.Equal("Stopped responding; canceled after 0 s", finished[0].Error);
        Assert.Equal(JobState.Completed, finished[1].State);
    }

    [Fact]
    public async Task ATestOfAFormatWithoutChecksumsSaysSo()
    {
        var a = new FakeArchive { Path = Path.Combine(_root, "x.tar"), Unverified = 3, Entries = [new("a", "a")] };
        using var jm = Manager(a);
        var j = await Run(jm, new JobRequest { Kind = JobKind.Test, Inputs = [a.Path] });
        Assert.Equal(3, j.Unverified);
        Assert.Equal("Read completely — 3 files have no stored checksum", TrayText.FinishedStatus(j));
        Assert.Equal("Archive read", TrayText.Completion(j).Title);
    }

    [Fact]
    public async Task ExtractSelectedTakesAFileExactlyAndNotEntriesBelowItsPath()
    {
        var a = Fake(new FakeEntry("a.pdf", "pdf"), new FakeEntry("a.pdf/x.cmd", "cmd"), new FakeEntry("docs/b.txt", "b"));
        using var jm = Manager(a);
        var r = ExtractTo(a);
        r.Include = ["a.pdf", "docs"];
        var j = await Run(jm, r);
        Assert.Equal(JobState.Completed, j.State);
        Assert.True(File.Exists(Path.Combine(_out, "docs", "b.txt")));
        Assert.Equal(2, Directory.GetFiles(_out, "*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData("docs/sub", "docs")]
    [InlineData("./docs/sub", "./docs/")]
    public async Task ExtractSelectedFromASubfolderOfATarWhoseNamesStartWithDotSlash(string include, string includeBase)
    {
        string tar = Path.Combine(_root, "dots.tar");
        using (var fs = File.Create(tar))
        using (var w = new System.Formats.Tar.TarWriter(fs, System.Formats.Tar.TarEntryFormat.Pax))
            foreach (var (name, text) in new[] { ("./docs/a.txt", "a"), ("./docs/sub/b.txt", "b"), ("./other.txt", "o") })
                w.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name)
                    { DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)) });
        using var jm = Manager();
        jm.OpenSource = ArchiveSources.Open;
        var r = new JobRequest { Kind = JobKind.Extract, Inputs = [tar], Output = _out, Include = [include], IncludeBase = includeBase };
        var j = await Run(jm, r);
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal("b", File.ReadAllText(Path.Combine(_out, "sub", "b.txt")));
        Assert.Single(Directory.GetFiles(_out, "*", SearchOption.AllDirectories));
    }

    // ------------------------------------------------------------------ the queue, history and exit

    [Fact]
    public async Task AThrowingSubscriberAndAReadOnlyHistoryDoNotStopTheQueue()
    {
        string history = Path.Combine(_root, "h", "history.json");
        Directory.CreateDirectory(Path.GetDirectoryName(history)!);
        File.WriteAllText(history, "[]");
        File.SetAttributes(history, FileAttributes.ReadOnly);
        var a = Fake(new FakeEntry("a.txt", "a"));
        using var jm = Manager(a, history: history);
        jm.JobFinished += _ => throw new InvalidOperationException("a broken subscriber");
        var first = await Run(jm, ExtractTo(a, Path.Combine(_root, "one")));
        var second = await Run(jm, ExtractTo(a, Path.Combine(_root, "two")));
        Assert.Equal(JobState.Completed, first.State);
        Assert.Equal(JobState.Completed, second.State);
        File.SetAttributes(history, FileAttributes.Normal);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("[{\"Name\":\"x\",\"Kind\":0,\"State\":0}]")]
    [InlineData("[{\"Name\":\"x\",\"Kind\":9,\"State\":3}]")]
    [InlineData("{ not json")]
    public void ADamagedHistoryLoadsNothingAndDoesNotStopOsmium(string json)
    {
        string history = Path.Combine(_root, "history.json");
        File.WriteAllText(history, json);
        using var jm = Manager(history: history);
        Assert.Empty(jm.Snapshot());
        Assert.False(jm.AnyActive);
    }

    [Fact]
    public void AnOldHistoryWithoutTheNewFieldsLoads()
    {
        string history = Path.Combine(_root, "history.json");
        File.WriteAllText(history, """[{"Name":"r","Kind":1,"State":3,"In":1,"Out":2,"Output":"o","Created":"2026-11-30T10:00:00","Seconds":0,"Error":null}]""");
        using var jm = Manager(history: history);
        var j = Assert.Single(jm.Snapshot());
        Assert.Equal(0, j.LeftOut);
        Assert.Equal(0, j.Warnings);
        Assert.Equal(1, j.Sequence);
    }

    [Fact]
    public async Task LeftOutAndUnverifiedArePersistedInTheHistory()
    {
        string history = Path.Combine(_root, "history.json");
        var a = new FakeArchive { Path = Path.Combine(_root, "x.tar"), Unverified = 2, Entries = [new("a", "a")] };
        using (var jm = Manager(a, history: history))
            await Run(jm, new JobRequest { Kind = JobKind.Test, Inputs = [a.Path] });
        using var again = Manager(history: history);
        Assert.Equal(2, Assert.Single(again.Snapshot()).Unverified);
    }

    [Fact]
    public async Task ReaderWarningsReachTheLogAndTheJobStaysCompletedWithWarningsAfterARestart()
    {
        string history = Path.Combine(_root, "history.json");
        var a = new FakeArchive
        {
            Path = Path.Combine(_root, "old.zip"), Entries = [new("a.txt", "a")],
            ReaderWarnings = ["the central directory was damaged; entries were found by scanning", "an extra field was cut short"],
        };
        JobSnapshot j;
        using (var jm = Manager(a, history: history))
        {
            j = await Run(jm, ExtractTo(a));
            var log = jm.GetLog(j.Id);
            Assert.Contains(log, l => l.Contains("warning: the central directory was damaged", StringComparison.Ordinal));
            Assert.Contains(log, l => l.Contains("warning: an extra field was cut short", StringComparison.Ordinal));
        }
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal(2, j.Warnings);
        Assert.Equal("Completed with warnings", TrayText.FinishedStatus(j));
        Assert.Equal("Extraction finished with warnings", TrayText.Completion(j).Title);
        using var again = Manager(history: history);
        var reloaded = Assert.Single(again.Snapshot());
        Assert.Equal(2, reloaded.Warnings);
        Assert.Equal("Completed with warnings", TrayText.FinishedStatus(reloaded));
    }

    [Fact]
    public void OnExitQueuedJobsAreCanceledAndNewOnesRefused()
    {
        using var hang = new ManualResetEventSlim();
        string history = Path.Combine(_root, "history.json");
        var a = new FakeArchive { Path = Path.Combine(_root, "stuck.zip"), Hang = hang, Entries = [new("a", "a")] };
        var jm = Manager(a, history: history);
        jm.WatchdogTimeout = TimeSpan.FromMilliseconds(100);
        jm.PauseAll();
        var queued = jm.Enqueue(new JobRequest { Kind = JobKind.Test, Inputs = [a.Path] });
        jm.Dispose();
        hang.Set();
        Assert.Equal(JobState.Canceled, jm.Snapshot().Single(j => j.Id == queued).State);
        Assert.Throws<InvalidOperationException>(() => jm.Enqueue(new JobRequest { Kind = JobKind.Test, Inputs = [a.Path] }));
        using var again = Manager(history: history);
        Assert.Contains(again.Snapshot(), j => j.State == JobState.Canceled);
    }

    [Fact]
    public async Task ResumeAllOpensEveryUnfinishedJobAndPauseNeverRevivesAFinishedOne()
    {
        var a = Fake(new FakeEntry("a.txt", "a"));
        using var jm = Manager(a);
        jm.PauseAll();
        var id = jm.Enqueue(ExtractTo(a));
        await Task.Delay(200, Ct);
        Assert.NotEqual(JobState.Completed, jm.Snapshot().Single(j => j.Id == id).State);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        jm.JobFinished += j => { if (j.Id == id) done.TrySetResult(); };
        jm.ResumeAll();
        await done.Task.WaitAsync(Timeout, Ct);
        jm.Pause(id);
        jm.Resume(id);
        Assert.Equal(JobState.Completed, jm.Snapshot().Single(j => j.Id == id).State);
    }

    [Fact]
    public async Task JobsRunOneAfterAnotherSoTheirMemoryNeverAddsUp()
    {
        var running = 0;
        var most = 0;
        var a = new FakeArchive
        {
            Path = Path.Combine(_root, "a.zip"), Entries = [new("a.txt", "a")],
            WhileRunning = () =>
            {
                int now = Interlocked.Increment(ref running);
                most = Math.Max(most, now);
                Thread.Sleep(50);
                Interlocked.Decrement(ref running);
            },
        };
        using var jm = Manager(a);
        var tasks = Enumerable.Range(0, 4).Select(i => Run(jm, ExtractTo(a, Path.Combine(_root, "o" + i)))).ToList();
        await Task.WhenAll(tasks);
        Assert.Equal(1, most);
    }

    [Fact]
    public async Task WhatAJobWritesIsBusyWhileItRunsAndAMinuteAfter()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var a = Fake(new FakeEntry("a.txt", "a"));
        using var jm = Manager(a);
        jm.Clock = () => now;
        var j = await Run(jm, ExtractTo(a));
        Assert.True(jm.IsBeingWritten(Path.Combine(_out, "a.txt")));
        Assert.False(jm.IsBeingWritten(Path.Combine(_root, "elsewhere.txt")));
        Assert.False(jm.IsBeingWritten(_out + "-twin"));
        now = now.AddSeconds(61);
        Assert.False(jm.IsBeingWritten(Path.Combine(_out, "a.txt")));
        Assert.Equal(JobState.Completed, j.State);
    }

    // ------------------------------------------------------------------ compress jobs

    private string Folder(params (string Name, string Text)[] files)
    {
        string dir = Path.Combine(_root, "in");
        foreach (var (name, text) in files)
        {
            string p = Path.Combine([dir, .. name.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
        }
        return dir;
    }

    [Fact]
    public async Task AZipJobWritesAZipThatOpensWithEveryFileIntact()
    {
        string dir = Folder(("a.txt", string.Concat(Enumerable.Repeat("zip job ", 500))), ("sub/b.jpg", "not really a jpeg"));
        var s = new OsmiumSettings();
        s.Compression.RecycleOriginals = true;
        using var jm = Manager(s: s);
        string zip = Path.Combine(_root, "in.zip");
        var j = await Run(jm, new JobRequest { Kind = JobKind.Compress, Inputs = [dir], Output = zip, Profile = "max" });
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal(0, j.LeftOut);
        using (var z = ZipFile.OpenRead(zip))
            foreach (var e in z.Entries.Where(e => e.Length > 0))
            {
                using var es = e.Open();
                var source = Path.Combine([_root, .. e.FullName.Split('/')]);
                Assert.Equal(SHA256.HashData(File.ReadAllBytes(source)), SHA256.HashData(es));
            }
        Assert.True(Directory.Exists(dir)); // the Recycle Bin option never applies to ZIP files
        Assert.Empty(_bin.Taken);
        var log = jm.GetLog(j.Id);
        Assert.Contains("kept the originals: the Recycle Bin option applies to .osa archives", log);
        Assert.Contains("the profile does not apply to ZIP files", log);
    }

    [Fact]
    public async Task AZipJobWithAPasswordIsRefusedBeforeAnyWork()
    {
        string dir = Folder(("a.txt", "a"));
        using var jm = Manager();
        string zip = Path.Combine(_root, "in.zip");
        var r = new JobRequest { Kind = JobKind.Compress, Inputs = [dir], Output = zip, Password = "secret words" };
        var j = await Run(jm, r);
        Assert.Equal(JobState.Failed, j.State);
        Assert.Equal(JobManager.ZipPasswordRefused, j.Error);
        Assert.False(File.Exists(zip));
        Assert.Null(r.Password);
    }

    [Fact]
    public async Task AnEmptyPasswordIsRefusedBeforePlanning()
    {
        string dir = Folder(("a.txt", "a"));
        using var jm = Manager();
        string osa = Path.Combine(_root, "in.osa");
        var j = await Run(jm, new JobRequest { Kind = JobKind.Compress, Inputs = [dir], Output = osa, Password = "" });
        Assert.Equal(JobState.Failed, j.State);
        Assert.Equal("A password cannot be empty.", j.Error);
        Assert.False(File.Exists(osa));
        Assert.DoesNotContain(jm.GetLog(j.Id), l => l.StartsWith("Scanning", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnExistingOutputIsRefusedBeforeScanning()
    {
        string dir = Folder(("a.txt", "a"));
        string osa = Path.Combine(_root, "in.osa");
        File.WriteAllText(osa, "someone else's file");
        using var jm = Manager();
        var j = await Run(jm, new JobRequest { Kind = JobKind.Compress, Inputs = [dir], Output = osa });
        Assert.Equal(JobState.Failed, j.State);
        Assert.Contains("already exists", j.Error, StringComparison.Ordinal);
        Assert.Equal("someone else's file", File.ReadAllText(osa));
    }

    [Fact]
    public async Task NothingToCompressWritesNoArchive()
    {
        using var jm = Manager();
        string osa = Path.Combine(_root, "none.osa");
        var j = await Run(jm, new JobRequest { Kind = JobKind.Compress, Inputs = [Path.Combine(_root, "missing.txt")], Output = osa });
        Assert.Equal(JobState.Failed, j.State);
        Assert.Equal(JobManager.NothingToCompress, j.Error);
        Assert.False(File.Exists(osa));
        Assert.Equal(1, j.LeftOut);
    }

    [Fact]
    public async Task AZipJobCountsAnInputTheScanSkippedOnce()
    {
        string dir = Folder(("a.txt", "kept"));
        string missing = Path.Combine(_root, "missing.txt");
        using var jm = Manager();
        var j = await Run(jm, new JobRequest { Kind = JobKind.Compress, Inputs = [dir, missing], Output = Path.Combine(_root, "skipped.zip") });
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal(1, j.LeftOut);
        Assert.Single(j.LeftOutDetails);
        Assert.Contains("missing.txt", j.LeftOutDetails[0]);
        lock (j.Log) Assert.Single(j.Log, l => l.StartsWith("left out: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACompressJobCountsALinkItDidNotFollowAsLeftOut()
    {
        string dir = Folder(("a.txt", string.Concat(Enumerable.Repeat("left out ", 300))));
        try { File.CreateSymbolicLink(Path.Combine(dir, "link.txt"), Path.Combine(dir, "a.txt")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Assert.Skip("symbolic links cannot be created here: " + e.Message); }
        using var jm = Manager();
        var j = await Run(jm, new JobRequest { Kind = JobKind.Compress, Inputs = [dir], Output = Path.Combine(_root, "l.osa"), Profile = "fast" });
        Assert.Equal(JobState.Completed, j.State);
        Assert.Equal(1, j.LeftOut);
        Assert.Single(j.LeftOutDetails);
        Assert.Equal("Completed — 1 file left out", TrayText.FinishedStatus(j));
        Assert.Equal(Osmium.Desktop.Link.NotifyKind.Warning, TrayText.CompletionKind(j));
    }

    [Fact]
    public async Task DuringABuildInputNeverPassesTheTotal()
    {
        string text = string.Concat(Enumerable.Repeat("identical content ", 4000));
        string dir = Folder(("1.txt", text), ("2.txt", text), ("3.txt", text));
        using var jm = Manager();
        var seen = new List<JobSnapshot>();
        var done = new TaskCompletionSource<JobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        jm.JobFinished += j => done.TrySetResult(j);
        jm.Enqueue(new JobRequest { Kind = JobKind.Compress, Inputs = [dir], Output = Path.Combine(_root, "d.osa"), Profile = "fast" });
        while (!done.Task.IsCompleted)
        {
            seen.AddRange(jm.Snapshot());
            await Task.Delay(1, Ct);
        }
        var end = await done.Task;
        Assert.All(seen.Where(s => s.BytesTotal > 0), s => Assert.True(s.BytesIn <= s.BytesTotal, $"{s.BytesIn} > {s.BytesTotal}"));
        Assert.Equal(3L * text.Length, end.BytesIn);
    }
}
