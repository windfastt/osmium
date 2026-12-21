using System.Text.Json;
using Osmium.Desktop.Jobs;

namespace Osmium.Desktop.Tests;

/// <summary>staging.json after a crash: pending folders, Finish and Leave, and records that must not be trusted.</summary>
public sealed class StagingRecoveryTests : IDisposable
{
    private readonly string _root = TestFolder.Create("osm-staging-");
    private readonly string _dest;
    private readonly string _file;
    private readonly List<string> _log = [];

    public StagingRecoveryTests()
    {
        _dest = Path.Combine(_root, "Downloads");
        _file = Path.Combine(_root, "local", "staging.json");
        Directory.CreateDirectory(_dest);
    }

    public void Dispose()
    {
        TestFolder.Delete(_root);
    }

    private StagingRecords Records() => new(_file, _log.Add);

    /// <summary>A record as a job adds it, then the process "ends" (a new <see cref="StagingRecords"/> reads it).</summary>
    private StagingRecord Crashed(params string[] files)
    {
        string staging = Path.Combine(_dest, ExtractTarget.NewStagingName());
        var r = Records().Add(staging, Path.Combine(_dest, "photos.zip"), _dest, Guid.NewGuid());
        Directory.CreateDirectory(staging);
        foreach (var f in files)
        {
            string path = Path.Combine([staging, .. f.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "data of " + f);
        }
        return r;
    }

    [Fact]
    public void AStoppedJobsFolderIsPendingWithItsFilesAndSize()
    {
        var r = Crashed("a.txt", "b.txt");
        var p = Assert.Single(Records().Pending());
        Assert.Equal(r.Id, p.Record.Id);
        Assert.Equal(2, p.Files);
        Assert.Equal("data of a.txt".Length + "data of b.txt".Length, p.Bytes);
    }

    [Fact]
    public void ARunningJobsRecordIsNotPendingInItsOwnProcess()
    {
        var records = Records();
        string staging = Path.Combine(_dest, ExtractTarget.NewStagingName());
        var r = records.Add(staging, Path.Combine(_dest, "x.zip"), _dest, Guid.NewGuid());
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "a"), "a");
        Assert.Empty(records.Pending());
        records.Remove(r);
        Assert.Empty(Records().Pending());
        Assert.True(File.Exists(Path.Combine(staging, "a"))); // removing a record never deletes files
    }

    [Fact]
    public void FinishMovesOneTopLevelFolderUpWithAFreeName()
    {
        Directory.CreateDirectory(Path.Combine(_dest, "photos"));
        var r = Crashed("photos/1.jpg", "photos/2.jpg");
        string? final = Records().Finish(r);
        Assert.Equal(Path.GetFullPath(Path.Combine(_dest, "photos (2)")), Path.GetFullPath(final!));
        Assert.True(File.Exists(Path.Combine(_dest, "photos (2)", "1.jpg")));
        Assert.False(Directory.Exists(r.Staging));
        Assert.Empty(Records().Pending());
    }

    [Fact]
    public void FinishRenamesTheFolderOfSeveralItemsToTheArchivesName()
    {
        var r = Crashed("a.txt", "b/c.txt");
        string? final = Records().Finish(r);
        Assert.Equal(Path.GetFullPath(Path.Combine(_dest, "photos")), Path.GetFullPath(final!));
        Assert.True(File.Exists(Path.Combine(_dest, "photos", "b", "c.txt")));
    }

    [Fact]
    public void LeaveKeepsEveryFileAndDropsTheRecord()
    {
        var r = Crashed("a.txt");
        Assert.Equal(r.Staging, Records().Leave(r));
        Assert.True(File.Exists(Path.Combine(r.Staging, "a.txt")));
        Assert.Empty(Records().Pending());
    }

    [Fact]
    public void GoneOrEmptyFoldersAreDroppedAndNoFileIsDeleted()
    {
        var gone = Crashed();
        Directory.Delete(gone.Staging);
        var empty = Crashed();
        var full = Crashed("keep.txt");
        var pending = Records().Pending();
        Assert.Equal(full.Id, Assert.Single(pending).Record.Id);
        Assert.False(Directory.Exists(empty.Staging));
        Assert.True(File.Exists(Path.Combine(full.Staging, "keep.txt")));
    }

    [Fact]
    public void ATruncatedFileIsIgnored()
    {
        Crashed("a.txt");
        string text = File.ReadAllText(_file);
        File.WriteAllText(_file, text[..(text.Length / 2)]);
        Assert.Empty(Records().Pending());
        Assert.Contains(_log, l => l.Contains("could not be read", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFileIsWrittenWholeWithNoTemporaryLeftBehind()
    {
        Crashed("a.txt");
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_file)!));
        Assert.NotNull(JsonSerializer.Deserialize<List<JsonElement>>(File.ReadAllText(_file)));
    }

    /// <summary>Writes a crafted record straight into staging.json.</summary>
    private StagingRecord Crafted(string staging, string destination)
    {
        var r = new StagingRecord(Guid.NewGuid().ToString("N"), staging, Path.Combine(destination, "x.zip"), destination, Guid.NewGuid(), DateTime.UtcNow);
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        File.WriteAllText(_file, JsonSerializer.Serialize(new[] { r }));
        return r;
    }

    private void AssertDroppedAndUntouched(StagingRecord r, string keep)
    {
        var records = Records();
        Assert.Null(records.Finish(r));
        Assert.True(File.Exists(keep), "nothing may move");
        Assert.Empty(records.Pending());
    }

    [Fact]
    public void ARecordOutsideItsDestinationIsDropped()
    {
        string elsewhere = Path.Combine(_root, "Elsewhere", ExtractTarget.NewStagingName());
        Directory.CreateDirectory(elsewhere);
        string keep = Path.Combine(elsewhere, "secret.txt");
        File.WriteAllText(keep, "x");
        AssertDroppedAndUntouched(Crafted(elsewhere, _dest), keep);
        Assert.Contains(_log, l => l.Contains("dropped", StringComparison.Ordinal));
    }

    [Fact]
    public void ARecordWithAnotherFolderNameIsDropped()
    {
        string folder = Path.Combine(_dest, "Documents");
        Directory.CreateDirectory(folder);
        string keep = Path.Combine(folder, "cv.docx");
        File.WriteAllText(keep, "x");
        AssertDroppedAndUntouched(Crafted(folder, _dest), keep);
    }

    [Fact]
    public void ARecordDeeperThanADirectChildIsDropped()
    {
        string deep = Path.Combine(_dest, "sub", ExtractTarget.NewStagingName());
        Directory.CreateDirectory(deep);
        string keep = Path.Combine(deep, "a.txt");
        File.WriteAllText(keep, "x");
        AssertDroppedAndUntouched(Crafted(deep, _dest), keep);
    }

    [Fact]
    public void APrefixTwinDestinationIsDropped()
    {
        string twin = _dest + "-y";
        string staging = Path.Combine(twin, ExtractTarget.NewStagingName());
        Directory.CreateDirectory(staging);
        string keep = Path.Combine(staging, "a.txt");
        File.WriteAllText(keep, "x");
        AssertDroppedAndUntouched(Crafted(staging, _dest), keep);
        Assert.False(StagingRecords.IsInside(staging, _dest));
    }

    [Fact]
    public void APathIsInsideADriveRootButNotInsideAPrefixTwin()
    {
        string root = Path.GetPathRoot(Path.GetFullPath(_root))!; // "/" here, such as "C:\" on Windows
        string staging = Path.Combine(root, ExtractTarget.NewStagingName());
        Assert.True(StagingRecords.IsInside(staging, root));
        Assert.True(StagingRecords.IsInside(Path.Combine(root, "x", "a.txt"), root));
        Assert.False(StagingRecords.IsInside(root, root));
        string x = Path.Combine(root, "x");
        Assert.True(StagingRecords.IsInside(Path.Combine(x, "a.txt"), x));
        Assert.False(StagingRecords.IsInside(Path.Combine(root, "x-y", "a.txt"), x));
        Assert.False(StagingRecords.IsInside(Path.Combine(root, "x-y"), x));
        Assert.Null(StagingRecords.Problem(new StagingRecord("r", staging, Path.Combine(root, "a.osa"), root, Guid.NewGuid(), DateTime.UtcNow)));
    }

    [Fact]
    public void AStagingFolderThatIsALinkIsDropped()
    {
        string target = Path.Combine(_root, "Target");
        Directory.CreateDirectory(target);
        string keep = Path.Combine(target, "a.txt");
        File.WriteAllText(keep, "x");
        string link = Path.Combine(_dest, ExtractTarget.NewStagingName());
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("symbolic links cannot be created here: " + e.Message);
        }
        AssertDroppedAndUntouched(Crafted(link, _dest), keep);
        Assert.True(Directory.Exists(link));
    }
}
