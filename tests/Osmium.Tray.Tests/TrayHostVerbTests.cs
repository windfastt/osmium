using Osmium.Core.Container;
using Osmium.Desktop.Ipc;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Tray;
using Osmium.Tray.Host;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Tests;

/// <summary>The Explorer verbs, password prompts and questions of the tray host, with a scripted window.</summary>
[Collection(TrayCollection.Name)]
public class TrayHostVerbTests
{
    private static string In(string folder, params string[] parts) => Path.Combine([folder, .. parts]);

    private static void WaitForJobs(TrayRig rig) =>
        rig.Until(() => rig.Host.Jobs.Snapshot().All(j => !j.IsActive), "the jobs to end");

    private static string Sample(TrayRig rig, string name = "notes.txt")
    {
        string f = In(rig.Folder, name);
        File.WriteAllText(f, string.Concat(Enumerable.Repeat("sample text for the verbs ", 400)));
        return f;
    }

    [Fact]
    public void WithEncryptByDefaultQuickCompressAsksTwiceAndCancelQueuesNothing()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(s => s.Security.EncryptByDefault = true, window: window);
        string f = Sample(rig);
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("compress-quick", null, [f])));
        Assert.Empty(rig.Host.Jobs.Snapshot());
        Assert.Equal(["ask-password: Password for notes.osa (confirm)"], window.Requests);
        Assert.False(File.Exists(In(rig.Folder, "notes.osa")));
    }

    [Fact]
    public void WithEncryptByDefaultAPasswordMakesAnEncryptedArchive()
    {
        var window = new RecordingWindow();
        window.Passwords.Enqueue("violet anchor meadow quartz");
        using var rig = new TrayRig(s => s.Security.EncryptByDefault = true, window: window);
        string f = Sample(rig);
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("compress-quick", "fast", [f])));
        WaitForJobs(rig);
        var job = Assert.Single(rig.Host.Jobs.Snapshot());
        Assert.Equal(JobState.Completed, job.State);
        Assert.Throws<PasswordRequiredException>(() => OsaReader.Open(job.Output!).Dispose());
    }

    [Fact]
    public void ZipWithEncryptByDefaultAsksFirstAndCancelIsTheDefault()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(s => s.Security.EncryptByDefault = true, window: window);
        string f = Sample(rig);
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("zip", null, [f])));
        Assert.Empty(rig.Host.Jobs.Snapshot());
        Assert.Equal([$"ask: Osmium: {TrayHost.ZipUnencryptedQuestion} [Make ZIP file/Cancel]"], window.Requests);
        window.Answers.Enqueue(true);
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("zip", null, [f])));
        WaitForJobs(rig);
        var job = Assert.Single(rig.Host.Jobs.Snapshot());
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(Path.GetFullPath(In(rig.Folder, "notes.zip")), Path.GetFullPath(job.Output!));
    }

    [Fact]
    public void ZipAsksWhereToSaveWhenTheOutputIsAskAndACancelQueuesNothing()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(s => s.General.Output = OutputLocation.Ask, window: window);
        string f = Sample(rig);
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("zip", null, [f])));
        Assert.Empty(rig.Host.Jobs.Snapshot());
        Assert.Equal(["pick-save: Save the archive as: notes.zip"], window.Requests);
    }

    [Fact]
    public void ItemsFromSeveralFoldersAskWhereToSave()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(window: window);
        Directory.CreateDirectory(In(rig.Folder, "a"));
        Directory.CreateDirectory(In(rig.Folder, "b"));
        string a = Sample(rig, Path.Combine("a", "x.txt")), b = Sample(rig, Path.Combine("b", "y.txt"));
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("compress-quick", null, [a, b])));
        Assert.Empty(rig.Host.Jobs.Snapshot());
        Assert.StartsWith("pick-save: Save the archive as: Archive ", window.Requests.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractHereUsesAStagingFolderAndExtractToAFreeName()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(window: window);
        string a = In(rig.Folder, "photos.zip");
        Directory.CreateDirectory(In(rig.Folder, "photos"));
        rig.Loop.Run(() => rig.Host.HandleBatchAsync(new InvocationBatch("extract-to", null, [a])));
        var job = Assert.Single(rig.Host.Jobs.Snapshot());
        Assert.Equal(Path.GetFullPath(In(rig.Folder, "photos (2)")), Path.GetFullPath(job.Output!));
    }

    [Fact]
    public void AWrongPasswordMarksTheNextPromptAsARetry()
    {
        var window = new RecordingWindow();
        window.Passwords.Enqueue("second try");
        using var rig = new TrayRig(window: window);
        string archive = In(rig.Folder, "secret.osa");
        rig.Host.ForgetPassword(archive);
        Assert.True(rig.Host.RetryMarked(archive));
        string? answer = null;
        var t = new Thread(() => answer = rig.Host.AskPassword(archive));
        t.Start();
        rig.Until(() => !t.IsAlive, "the prompt");
        Assert.Equal("second try", answer);
        Assert.Equal(["ask-password: Password for secret.osa (retry)"], window.Requests);
        Assert.False(rig.Host.RetryMarked(archive));
    }

    [Fact]
    public void JobQuestionsGoToTheWindowWithTheirSafeDefaults()
    {
        var window = new RecordingWindow();
        using var rig = new TrayRig(window: window);
        bool yes = true;
        var t = new Thread(() => yes = rig.Host.Jobs.ConfirmLargeExpansion!(In(rig.Folder, "bomb.zip"), 1500.4, 1L << 40));
        t.Start();
        rig.Until(() => !t.IsAlive, "the question");
        Assert.False(yes); // no answer is Stop
        Assert.Contains("bomb.zip expands to more than 1,500 times its size (about 1024.00 GB). Archives like this are sometimes made to fill the disk. Extract anyway? [Extract anyway/Stop]",
            window.Requests.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnfinishedExtractionIsShownOnceWithItsRecordAsTheTag()
    {
        string dest = In(Work.NewFolder(), "Downloads");
        Directory.CreateDirectory(dest);
        var records = new StagingRecords(StagingRecords.DefaultFile);
        string staging = In(dest, ExtractTarget.NewStagingName());
        var r = records.Add(staging, In(dest, "photos.zip"), dest, Guid.NewGuid());
        Directory.CreateDirectory(staging);
        File.WriteAllText(In(staging, "a.jpg"), "a");
        File.WriteAllText(In(staging, "b.jpg"), "b");
        try
        {
            var window = new RecordingWindow();
            window.Answers.Enqueue(true);
            using var rig = new TrayRig(window: window);
            var (kind, title, body) = Assert.Single(rig.Icon.Balloons);
            Assert.Equal(NotifyKind.Info, kind);
            Assert.Equal("Osmium stopped before it finished extracting", title);
            Assert.StartsWith("Osmium stopped before it finished extracting photos.zip. 2 files are in ", body, StringComparison.Ordinal);
            Assert.Single(rig.Host.StagingPageNow().Items);
            // A suppressed balloon leaves the record for the Jobs page; a click asks and Finish moves the files.
            rig.Events.OnBalloonShown();
            rig.Events.OnBalloonClicked();
            rig.Loop.Pump();
            rig.Until(() => rig.Host.StagingPageNow().Items.Count == 0, "the record to be finished");
            Assert.True(File.Exists(In(dest, "photos", "a.jpg")));
            Assert.Contains("[Finish/Leave as it is, yes default]", window.Requests.Single(), StringComparison.Ordinal);
        }
        finally { records.Leave(r); }
    }
}
