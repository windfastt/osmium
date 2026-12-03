using System.Diagnostics;
using Osmium.Desktop.Archives;

namespace Osmium.Desktop.Tests.Archives;

/// <summary>Folder links for tests: a junction on Windows (no privilege needed), a symbolic link elsewhere.</summary>
internal static class Links
{
    /// <summary>Makes <paramref name="link"/> point at the folder <paramref name="target"/>; false when this system
    /// does not let the test make one.</summary>
    public static bool Folder(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            p!.WaitForExit();
            return Directory.Exists(link);
        }
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>The temporary folder for opened, dragged and copied files: what is deleted, what is kept, and where.</summary>
public sealed class TempSessionTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "osm-session-" + Guid.NewGuid().ToString("N")[..8]);

    public TempSessionTests() => Directory.CreateDirectory(_base);

    public void Dispose()
    {
        try { Directory.Delete(_base, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Root => Path.Combine(_base, "tmp");
    private string Kept => Path.Combine(_base, "kept");

    private TempSession Start() => TempSession.Start(Root, Kept);

    private static string Write(string folder, string rel, string text)
    {
        string path = Path.Combine(folder, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static void Change(string path)
    {
        File.AppendAllText(path, " changed");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
    }

    private IEnumerable<string> KeptFiles() => Directory.Exists(Kept) ? Directory.EnumerateFiles(Kept, "*", SearchOption.AllDirectories) : [];

    [Fact]
    public void OperationFoldersAreUniqueAndEmpty()
    {
        var s = Start();
        string a = s.NewOperationFolder(), b = s.NewOperationFolder();
        Assert.NotEqual(a, b);
        Assert.Empty(Directory.EnumerateFileSystemEntries(a));
        Assert.True(PathContainment.IsBelow(s.Folder, a));
        Assert.Matches("^[0-9a-f]{12}$", Path.GetFileName(s.Folder));
        Assert.True(File.Exists(Path.Combine(s.Folder, TempSession.LockName)));
        s.Close();
    }

    [Fact]
    public void UnchangedFilesAreDeletedOnDispose()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string f = Write(op, "report.txt", "hello");
        s.Record(op, [f], "photos.osa", encrypted: false);
        var r = s.Close();
        Assert.False(File.Exists(f));
        Assert.Equal(1, r.Deleted);
        Assert.Empty(r.Kept);
        Assert.False(Directory.Exists(s.Folder));
    }

    [Fact]
    public void AChangedFileSurvivesDisposeAndMovesToKept()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string f = Write(op, Path.Combine("docs", "notes.txt"), "hello");
        s.Record(op, [f], "photos.osa", encrypted: false);
        Change(f);
        var changed = Assert.Single(s.Changed());
        Assert.Equal("notes.txt", changed.Name);
        var r = s.Close();
        var kept = Assert.Single(r.Kept);
        Assert.True(kept.Moved);
        Assert.True(File.Exists(kept.Path));
        Assert.EndsWith(Path.Combine("docs", "notes.txt"), kept.Path);
        Assert.Contains(" photos", Path.GetRelativePath(Kept, kept.Path));
        Assert.Equal("hello changed", File.ReadAllText(kept.Path));
        Assert.Equal("Osmium kept 1 file you changed after opening them from archives.", r.Message());
    }

    [Fact]
    public void ACopyFromAnEncryptedArchiveIsKeptWithANoteThatItIsNotEncrypted()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string f = Write(op, "secret.txt", "plain");
        s.Record(op, [f], "vault.osa", encrypted: true);
        Change(f);
        Assert.True(Assert.Single(s.Changed()).Encrypted);
        var r = s.Close();
        var kept = Assert.Single(r.Kept);
        Assert.True(kept.Encrypted);
        string group = Path.GetDirectoryName(kept.Path)!;
        Assert.EndsWith("vault - not encrypted", group);
        string note = Path.Combine(group, TempSession.KeptNoteName);
        Assert.True(File.Exists(note));
        Assert.Contains("not encrypted", File.ReadAllText(note));
        Assert.Contains("vault.osa", File.ReadAllText(note));
        Assert.Equal("Osmium kept 1 file you changed after opening them from archives. It came from an encrypted archive and is not encrypted.", r.Message());
    }

    [Fact]
    public void TheMessageCountsDecryptedCopiesAmongOthers()
    {
        var r = new CleanupResult([
            new KeptFile("a", "a", "x.osa", true, true), new KeptFile("b", "b", "y.zip", false, true),
            new KeptFile("c", "c", "y.zip", false, true)], 0, 0, 0);
        Assert.Equal("Osmium kept 3 files you changed after opening them from archives. 1 of them came from encrypted archives and is not encrypted.", r.Message());
    }

    [Fact]
    public void AnUnrecordedNewFileIsKept()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string saved = Write(op, "saved by a program.txt", "new");
        var r = s.Close();
        Assert.True(Assert.Single(r.Kept).Moved);
        Assert.False(File.Exists(saved));
        Assert.Single(KeptFiles());
    }

    [Fact]
    public void StaleSessionsAreCleanedByTheirRecord()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string same = Write(op, "same.txt", "x"), changed = Write(op, "changed.txt", "y");
        s.Record(op, [same, changed], "a.zip", false);
        Change(changed);
        s.Release(); // the window process exits: nothing deleted
        Assert.True(File.Exists(same));
        Assert.True(File.Exists(changed));
        var r = TempSession.CleanupStale(Root, Kept);
        Assert.False(File.Exists(same));
        Assert.Equal(1, r.Deleted);
        Assert.Single(r.Kept);
        Assert.False(Directory.Exists(s.Folder));
    }

    [Fact]
    public void AMissingRecordKeepsEveryFile()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string f = Write(op, "a.txt", "x");
        s.Record(op, [f], "a.zip", false);
        s.Release();
        File.Delete(Path.Combine(s.Folder, TempSession.RecordName));
        var r = TempSession.CleanupStale(Root, Kept);
        Assert.Equal(0, r.Deleted);
        Assert.Single(r.Kept);
        Assert.Single(KeptFiles());
    }

    [Fact]
    public void AnUnreadableRecordKeepsEveryFile()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string f = Write(op, "a.txt", "x");
        s.Record(op, [f], "a.zip", false);
        s.Release();
        File.WriteAllText(Path.Combine(s.Folder, TempSession.RecordName), "{ not json");
        var r = TempSession.CleanupStale(Root, Kept);
        Assert.Equal(0, r.Deleted);
        Assert.Single(KeptFiles());
    }

    [Fact]
    public void ALinkInsideTheRootIsRemovedWithoutTouchingItsTarget()
    {
        string outside = Path.Combine(_base, "outside");
        string precious = Write(outside, "precious.txt", "keep me");
        var s = Start();
        string op = s.NewOperationFolder();
        if (!Links.Folder(Path.Combine(op, "link"), outside)) Assert.Skip("This system does not let the test make a folder link.");
        if (!Links.Folder(Path.Combine(Root, "rootlink"), outside)) Assert.Skip("This system does not let the test make a folder link.");
        s.Release();
        var r = TempSession.CleanupStale(Root, Kept);
        Assert.True(File.Exists(precious));
        Assert.Equal("keep me", File.ReadAllText(precious));
        Assert.False(Directory.Exists(Path.Combine(op, "link")));
        Assert.False(Directory.Exists(Path.Combine(Root, "rootlink")));
        Assert.Equal(2, r.LinksRemoved);
    }

    [Fact]
    public void AFileLinkInsideIsRemovedAsALink()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("File symbolic links need a privilege on Windows; the folder junction case covers links there.");
        string outside = Write(Path.Combine(_base, "out"), "target.txt", "target");
        var s = Start();
        string op = s.NewOperationFolder();
        File.CreateSymbolicLink(Path.Combine(op, "l.txt"), outside);
        s.Close();
        Assert.True(File.Exists(outside));
        Assert.False(File.Exists(Path.Combine(op, "l.txt")));
    }

    [Fact]
    public void APathOutsideTheOperationFolderIsRefused()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string outside = Write(_base, "elsewhere.txt", "x");
        Assert.Throws<IOException>(() => s.Record(op, [outside], "a.zip", false));
        Assert.Throws<IOException>(() => s.Record(Path.Combine(_base, "x"), [], "a.zip", false));
        string sibling = Write(op + "-x", "f.txt", "x");
        Assert.Throws<IOException>(() => s.Record(op, [sibling], "a.zip", false));
        s.Close();
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void ALockedFileIsToleratedAndKept()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Only Windows refuses to move or delete a file that is open.");
        var s = Start();
        string op = s.NewOperationFolder();
        string f = Write(op, "open.txt", "x");
        s.Record(op, [f], "a.zip", false);
        Change(f);
        CleanupResult r;
        using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read)) r = s.Close();
        var kept = Assert.Single(r.Kept);
        Assert.False(kept.Moved);
        Assert.True(File.Exists(f));
        var again = TempSession.CleanupStale(Root, Kept);
        Assert.True(Assert.Single(again.Kept).Moved);
    }

    [Fact]
    public void NothingUnderKeptIsEverDeleted()
    {
        string old = Write(Kept, Path.Combine("2026-01-01 0000 x", "a.txt"), "mine");
        var s = Start();
        string op = s.NewOperationFolder();
        string f = Write(op, "a.txt", "x");
        s.Record(op, [f], "x.zip", false);
        s.Close();
        TempSession.CleanupStale(Root, Kept);
        Assert.True(File.Exists(old));
        Assert.Throws<ArgumentException>(() => TempSession.Start(Root, Path.Combine(Root, "kept")));
    }

    [Fact]
    public void ASessionAnotherProcessHoldsIsSkippedUntilReleased()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string f = Write(op, "a.txt", "x");
        s.Record(op, [f], "a.zip", false);
        s.Release();
        // Another process holds the session's lock (its own handle without sharing).
        using (new FileStream(Path.Combine(s.Folder, TempSession.LockName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var r = TempSession.CleanupStale(Root, Kept);
            Assert.Equal(1, r.SessionsSkipped);
            Assert.True(File.Exists(f));
        }
        var after = TempSession.CleanupStale(Root, Kept);
        Assert.Equal(1, after.Deleted);
        Assert.False(File.Exists(f));
    }

    [Fact]
    public void ALiveSessionOfThisProcessIsSkipped()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string f = Write(op, "a.txt", "x");
        s.Record(op, [f], "a.zip", false);
        var r = TempSession.CleanupStale(Root, Kept);
        Assert.Equal(1, r.SessionsSkipped);
        Assert.True(File.Exists(f));
        s.Close();
    }

    [Fact]
    public void ASessionWhoseProcessExitedKeepsEveryFileUntilCleanup()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string f = Write(op, "a.txt", "x");
        s.Record(op, [f], "a.zip", false);
        s.Release();
        Assert.True(File.Exists(f));
        Assert.True(File.Exists(Path.Combine(s.Folder, TempSession.RecordName)));
        TempSession.CleanupStale(Root, Kept);
        Assert.False(File.Exists(f));
    }

    [Fact]
    public void RemovingAFailedOperationLeavesRecordedFiles()
    {
        var s = Start();
        string op = s.NewOperationFolder();
        string handed = Write(op, "handed.txt", "x");
        s.Record(op, [handed], "a.zip", false);
        string partial = Write(op, "partial.txt", "half");
        s.RemoveOperation(op);
        Assert.True(File.Exists(handed));
        Assert.False(File.Exists(partial));
        string op2 = s.NewOperationFolder();
        Write(op2, "x.txt", "x");
        s.RemoveOperation(op2);
        Assert.False(Directory.Exists(op2));
        s.Close();
    }
}

/// <summary>The one banner for changed copies, and saving them.</summary>
public sealed class ChangedCopiesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "osm-changed-" + Guid.NewGuid().ToString("N")[..8]);

    public ChangedCopiesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void TheMessageCountsAndSaysWhatIsNotEncrypted()
    {
        Assert.Equal("", ChangedCopies.Message([]));
        Assert.Equal("1 file you opened was changed. Archives are read-only here.", ChangedCopies.Message([new("a", "a", "x.zip", false)]));
        Assert.Equal("1 file you opened was changed. Archives are read-only here. This copy came from an encrypted archive and is not encrypted.",
            ChangedCopies.Message([new("a", "a", "x.osa", true)]));
        Assert.Equal("2 files you opened were changed. Archives are read-only here.",
            ChangedCopies.Message([new("a", "a", "x.zip", false), new("b", "b", "x.zip", false)]));
        Assert.Equal("2 files you opened were changed. Archives are read-only here. These copies came from encrypted archives and are not encrypted.",
            ChangedCopies.Message([new("a", "a", "x.osa", true), new("b", "b", "y.osa", true)]));
        Assert.Equal("3 files you opened were changed. Archives are read-only here. 1 of them came from encrypted archives and is not encrypted.",
            ChangedCopies.Message([new("a", "a", "x.osa", true), new("b", "b", "y.zip", false), new("c", "c", "y.zip", false)]));
    }

    [Fact]
    public void SavingCopiesNeverReplacesAFile()
    {
        string a = Path.Combine(_root, "op-1", "report.txt"), b = Path.Combine(_root, "op-2", "report.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(a)!);
        Directory.CreateDirectory(Path.GetDirectoryName(b)!);
        File.WriteAllText(a, "first");
        File.WriteAllText(b, "second");
        string dest = Path.Combine(_root, "saved");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "report.txt"), "already there");
        var written = ChangedCopies.SaveAll([new(a, "report.txt", "x.zip", false), new(b, "report.txt", "x.zip", false)], dest, out var failed);
        Assert.Empty(failed);
        Assert.Equal(["report (2).txt", "report (3).txt"], written.Select(Path.GetFileName));
        Assert.Equal("already there", File.ReadAllText(Path.Combine(dest, "report.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(dest, "report (3).txt")));
    }
}
