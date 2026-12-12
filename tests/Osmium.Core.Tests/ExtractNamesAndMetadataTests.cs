using System.Diagnostics;
using Osmium.Core.Archives;
using Osmium.Core.Archives.Foreign;
using Osmium.Core.Container;
using Osmium.Core.Tests.Foreign;
using static Osmium.Core.Tests.ExtractSafetyTests;

namespace Osmium.Core.Tests;

/// <summary>
/// Long names, read-only targets and stored metadata never stall extraction or lose a file: part names fit 255
/// characters, Overwrite replaces a read-only file at once, System is never restored on a file, a broken file is kept
/// only when it failed verification, and nothing this run did not create is deleted.
/// </summary>
public class ExtractNamesAndMetadataTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string P(TempDir t, params string[] parts) => Path.Combine([t.Path, .. parts]);

    private static ExtractResult Extract(string archive, string destination, ExtractOptions? options = null)
    {
        using var r = OsaReader.Open(archive);
        return Extractor.Extract(r, destination, null, options, null, Ct);
    }

    [Theory]
    [InlineData(236)]
    [InlineData(237)]
    [InlineData(255)]
    public void AFileWithALongNameExtractsAndIsSalvaged(int length)
    {
        using var t = new TempDir();
        string name = new string('n', length - 4) + ".txt";
        string archive = Write(P(t, "a.osa"), [("dir", null), ("dir/" + name, Data("long name"))]);

        var res = Extract(archive, P(t, "x"));
        Assert.True(res.FilesOk == 1, string.Join("; ", res.Errors));
        Assert.Equal("long name", File.ReadAllText(P(t, "x", "dir", name)));

        var salvaged = Salvage.Run(archive, P(t, "s"), null, null, Ct);
        Assert.Equal(1, salvaged.FilesRecovered);
        Assert.Equal("long name", File.ReadAllText(P(t, "s", "dir", name)));
    }

    [Fact]
    public void APartNameKeepsItsDirectoryAndFitsWithAnyMarker()
    {
        string dir = Path.GetFullPath("d");
        string target = Path.Combine(dir, new string('a', 255));
        foreach (var (marker, bytes) in new[] { (".osmium-part-", 3), (".partial-", 4), (".partial-", 16) })
        {
            string part = Extractor.PartName(target, marker, bytes);
            Assert.Equal(dir, Path.GetDirectoryName(part));
            Assert.Equal(255, Path.GetFileName(part).Length);
            Assert.StartsWith(Extractor.PartPrefix(target, marker, bytes * 2), part);
        }
    }

    [Fact]
    public void OverwriteReplacesAReadOnlyFileAtOnce()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "A read-only file refuses to be replaced on Windows only; elsewhere the folder decides.");
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("f.txt", Data("new"))]);
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        string target = Path.Combine(dest, "f.txt");
        File.WriteAllText(target, "old");
        File.SetAttributes(target, FileAttributes.ReadOnly);
        var sw = Stopwatch.StartNew();
        var res = Extract(archive, dest, new ExtractOptions { Overwrite = OverwriteMode.Overwrite });
        Assert.True(res.FilesOk == 1, string.Join("; ", res.Errors));
        Assert.Equal("new", File.ReadAllText(target));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed.TotalSeconds:F1} s");
    }

    [Fact]
    public void AReplaceThatIsDeniedFailsAtOnceAndACancelStopsTheWait()
    {
        using var t = new TempDir();
        string source = P(t, "source.txt");
        File.WriteAllText(source, "x");
        // A folder in the way is a permanent error everywhere (Windows reports it as access denied): no retries, even
        // with a live token.
        Directory.CreateDirectory(P(t, "folder"));
        var sw = Stopwatch.StartNew();
        var e = Record.Exception(() => Osmium.Core.IO.FileRetry.Move(source, P(t, "folder"), overwrite: true, Ct));
        Assert.True(e is IOException or UnauthorizedAccessException, e?.ToString() ?? "no exception");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"took {sw.Elapsed.TotalSeconds:F1} s");
        Assert.True(File.Exists(source));
        // A cancelled token stops at the first error.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.Cancel();
        sw.Restart();
        Assert.True(Record.Exception(() => Osmium.Core.IO.FileRetry.Move(source, P(t, "folder"), overwrite: true, cts.Token)) is not null);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void AReplaceThatThePermissionsDenyFailsAtOnce()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows permissions (access control lists) are needed to deny a replace.");
        using var t = new TempDir();
        string source = P(t, "source.txt");
        File.WriteAllText(source, "new");
        string folder = P(t, "locked");
        Directory.CreateDirectory(folder);
        string target = Path.Combine(folder, "f.txt");
        File.WriteAllText(target, "old");
        // Neither the file may be deleted nor the folder delete what it holds: replacing it is denied for good.
        var everyone = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null);
        var fileRule = new System.Security.AccessControl.FileSystemAccessRule(everyone, System.Security.AccessControl.FileSystemRights.Delete,
            System.Security.AccessControl.AccessControlType.Deny);
        var folderRule = new System.Security.AccessControl.FileSystemAccessRule(everyone, System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
            System.Security.AccessControl.AccessControlType.Deny);
        var fileAcl = new FileInfo(target).GetAccessControl();
        fileAcl.AddAccessRule(fileRule);
        new FileInfo(target).SetAccessControl(fileAcl);
        var folderAcl = new DirectoryInfo(folder).GetAccessControl();
        folderAcl.AddAccessRule(folderRule);
        new DirectoryInfo(folder).SetAccessControl(folderAcl);
        try
        {
            var sw = Stopwatch.StartNew();
            var e = Record.Exception(() => Osmium.Core.IO.FileRetry.Move(source, target, overwrite: true, Ct));
            Assert.True(e is IOException or UnauthorizedAccessException, e?.ToString() ?? "no exception");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"took {sw.Elapsed.TotalSeconds:F1} s");
            Assert.Equal("old", File.ReadAllText(target));
            Assert.True(File.Exists(source));
        }
        finally
        {
            folderAcl.RemoveAccessRule(folderRule);
            new DirectoryInfo(folder).SetAccessControl(folderAcl);
            fileAcl.RemoveAccessRule(fileRule);
            new FileInfo(target).SetAccessControl(fileAcl);
        }
    }

    [Fact]
    public void AReplaceOfAFileAnotherProgramHoldsWaitsForItAndStopsOnCancel()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to replace a file another program has open.");
        using var t = new TempDir();
        string source = P(t, "source.txt");
        File.WriteAllText(source, "new");
        string target = P(t, "f.txt");
        File.WriteAllText(target, "old");
        // Held as a scanner holds it: readable by others, never deleted. A cancel ends the wait well before its end.
        using (var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            // Cancelled from a thread of its own: a timer of the busy thread pool can fire seconds late.
            var canceller = new Thread(() => { Thread.Sleep(300); cts.Cancel(); }) { IsBackground = true };
            var sw = Stopwatch.StartNew();
            canceller.Start();
            var e = Record.Exception(() => Osmium.Core.IO.FileRetry.Move(source, target, overwrite: true, cts.Token));
            Assert.True(e is IOException or UnauthorizedAccessException, e?.ToString() ?? "no exception");
            Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(250), $"gave up after {sw.Elapsed.TotalMilliseconds:F0} ms, before the cancel");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed.TotalSeconds:F1} s");
        }
        Assert.Equal("old", File.ReadAllText(target));
        // Let go while the replace waits: it goes through.
        var holder = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = new Thread(() => { Thread.Sleep(300); holder.Dispose(); }) { IsBackground = true };
        try
        {
            release.Start();
            Osmium.Core.IO.FileRetry.Move(source, target, overwrite: true, Ct);
        }
        finally
        {
            release.Join();
            holder.Dispose();
        }
        Assert.Equal("new", File.ReadAllText(target));
    }

    [Fact]
    public void AReplaceDeniedWhileTheFileInTheWayWentAwayIsTriedAgain()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows denies a replace while the file in the way is being deleted.");
        using var t = new TempDir();
        string source = P(t, "source.txt");
        File.WriteAllText(source, "new");
        string target = P(t, "f.txt");
        // As when the file being deleted at the name is gone by the time its denial is looked into: the next attempt
        // finds the name free.
        Osmium.Core.IO.FileRetry.BeforeMoveOverride = attempt =>
        {
            if (attempt == 0) throw new UnauthorizedAccessException("Access to the path is denied.");
        };
        try
        {
            Osmium.Core.IO.FileRetry.Move(source, target, overwrite: true, Ct);
        }
        finally
        {
            Osmium.Core.IO.FileRetry.BeforeMoveOverride = null;
        }
        Assert.Equal("new", File.ReadAllText(target));
    }

    [Fact]
    public void SystemIsNeverRestoredOnAFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "File attributes such as System exist on Windows only.");
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("desktop.ini", Data("[.ShellClassInfo]"))],
            fileAttributes: FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReadOnly);
        string dest = P(t, "out");
        Assert.Equal(1, Extract(archive, dest).FilesOk);
        var a = File.GetAttributes(Path.Combine(dest, "desktop.ini"));
        Assert.Equal(FileAttributes.Hidden | FileAttributes.ReadOnly, a & (FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReadOnly));
    }

    [Fact]
    public void ATimeTheFileSystemRefusesStillLeavesTheAttributesSet()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "File attributes such as Hidden exist on Windows only, and only Windows refuses times before 1601.");
        using var t = new TempDir();
        var before1601 = new DateTime(1500, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string file = P(t, "f.txt"), folder = P(t, "d");
        File.WriteAllText(file, "x");
        Directory.CreateDirectory(folder);
        try
        {
            Extractor.ApplyFileMetadata(file, new ArchiveEntry
            {
                Path = "f.txt", ModifiedUtc = before1601, CreatedUtc = before1601, Attributes = FileAttributes.ReadOnly | FileAttributes.Hidden,
            }, new ExtractOptions());
            Assert.Equal(FileAttributes.ReadOnly | FileAttributes.Hidden, File.GetAttributes(file) & (FileAttributes.ReadOnly | FileAttributes.Hidden));
            var entry = new ArchiveEntry { Path = "d", Kind = EntryKind.Directory, ModifiedUtc = before1601, Attributes = FileAttributes.Directory | FileAttributes.Hidden };
            Extractor.ApplyCreatedFolderMetadata([(entry, folder)], [folder], StringComparer.OrdinalIgnoreCase, new ExtractOptions());
            Assert.True((File.GetAttributes(folder) & FileAttributes.Hidden) != 0);
        }
        finally
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [Fact]
    public void OverwriteNeverReplacesTheDesktopIniOfACustomisedFolder()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Explorer reads desktop.ini in a ReadOnly or System folder on Windows only.");
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("desktop.ini", Data("[.ShellClassInfo]\r\nIconResource=\\\\host\\share\\x.ico"))]);
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "desktop.ini"), "the user's own");
        File.SetAttributes(dest, FileAttributes.Directory | FileAttributes.ReadOnly);
        try
        {
            var res = Extract(archive, dest, new ExtractOptions { Overwrite = OverwriteMode.Overwrite });
            Assert.Equal(1, res.Renamed);
            Assert.Equal("the user's own", File.ReadAllText(Path.Combine(dest, "desktop.ini")));
            Assert.True(File.Exists(Path.Combine(dest, "desktop (2).ini")));
        }
        finally
        {
            File.SetAttributes(dest, FileAttributes.Directory);
        }
    }

    [Theory]
    [InlineData(OverwriteMode.Rename)]
    [InlineData(OverwriteMode.Overwrite)]
    [InlineData(OverwriteMode.Skip)]
    [InlineData(OverwriteMode.Fail)]
    public void AnArchivesDesktopIniGetsAFreeNameInACustomisedFolder(OverwriteMode mode)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Explorer reads desktop.ini in a ReadOnly or System folder on Windows only.");
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("desktop.ini", Data("[.ShellClassInfo]\r\nIconResource=\\\\host\\share\\x.ico"))]);
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.SetAttributes(dest, FileAttributes.Directory | FileAttributes.ReadOnly);
        try
        {
            // No desktop.ini there yet: the archive's would be read by Explorer under its own name, in every mode.
            var res = Extract(archive, dest, new ExtractOptions { Overwrite = mode });
            Assert.True(res.FilesOk == 1, string.Join("; ", res.Errors));
            Assert.Equal(1, res.Renamed);
            Assert.False(File.Exists(Path.Combine(dest, "desktop.ini")));
            Assert.True(File.Exists(Path.Combine(dest, "desktop (2).ini")));
        }
        finally
        {
            File.SetAttributes(dest, FileAttributes.Directory);
        }
    }

    [Fact]
    public void ADesktopIniOfAnotherFormatGetsAFreeNameInASystemFolder()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Explorer reads desktop.ini in a ReadOnly or System folder on Windows only.");
        using var s = new GuardedExtractorTests.Setup();
        Directory.CreateDirectory(s.Out);
        File.SetAttributes(s.Out, FileAttributes.Directory | FileAttributes.System);
        try
        {
            var r = s.Extract([MemoryEntry.File("desktop.ini", "[.ShellClassInfo]")]);
            Assert.Equal(1, r.FilesOk);
            Assert.Equal(1, r.Renamed);
            Assert.Equal(["desktop (2).ini"], s.FilesUnder());
        }
        finally
        {
            File.SetAttributes(s.Out, FileAttributes.Directory);
        }
    }

    [Fact]
    public void ADesktopIniKeepsItsNameInAnOrdinaryFolder()
    {
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("sub", null), ("sub/desktop.ini", Data("[.ShellClassInfo]"))]);
        string dest = P(t, "out");
        var res = Extract(archive, dest);
        Assert.Equal(0, res.Renamed);
        Assert.True(File.Exists(P(t, "out", "sub", "desktop.ini")));
    }

    [Fact]
    public void KeepBrokenKeepsNoVerifiedFileWhoseReplacementWasRefused()
    {
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("f.txt", Data("verified"))]);
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "f.txt"), "old");
        var res = Extract(archive, dest, new ExtractOptions
        {
            Overwrite = OverwriteMode.Overwrite,
            KeepBroken = true,
            BeforeReplace = _ => throw new IOException("refused"),
        });
        Assert.Equal(1, res.FilesFailed);
        Assert.Equal(["f.txt"], Directory.GetFiles(dest).Select(Path.GetFileName));
    }

    [Fact]
    public void ACancelInBeforeReplaceStopsTheExtractionAndLeavesNoPart()
    {
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("f.txt", Data("verified"))]);
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "f.txt"), "old");
        var e = Record.Exception(() => Extract(archive, dest, new ExtractOptions
        {
            Overwrite = OverwriteMode.Overwrite,
            BeforeReplace = _ => throw new OperationCanceledException(),
        }));
        Assert.True(e is OperationCanceledException || e is AggregateException { InnerException: OperationCanceledException }, e?.ToString() ?? "no exception");
        Assert.Equal(["f.txt"], Directory.GetFiles(dest).Select(Path.GetFileName));
        Assert.Equal("old", File.ReadAllText(Path.Combine(dest, "f.txt")));
    }

    [Fact]
    public void OverwriteOntoALinkReplacesTheLinkAndSaysSo()
    {
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("f.txt", Data("new"))]);
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        string elsewhere = P(t, "elsewhere.txt");
        File.WriteAllText(elsewhere, "not to be touched");
        try { File.CreateSymbolicLink(Path.Combine(dest, "f.txt"), elsewhere); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Assert.Skip("Symbolic links cannot be created here."); }
        var res = Extract(archive, dest, new ExtractOptions { Overwrite = OverwriteMode.Overwrite });
        Assert.Equal(1, res.FilesOk);
        Assert.Null(new FileInfo(Path.Combine(dest, "f.txt")).LinkTarget);
        Assert.Equal("new", File.ReadAllText(Path.Combine(dest, "f.txt")));
        Assert.Equal("not to be touched", File.ReadAllText(elsewhere));
        Assert.Contains(res.Warnings, w => w == Extractor.LinkReplaced("f.txt"));
    }

    [Fact]
    public void SalvageOverwriteOntoALinkReplacesTheLinkAndSaysSo()
    {
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("f.txt", Data("new"))]);
        string dest = P(t, "out");
        Directory.CreateDirectory(dest);
        string elsewhere = P(t, "elsewhere.txt");
        File.WriteAllText(elsewhere, "not to be touched");
        try { File.CreateSymbolicLink(Path.Combine(dest, "f.txt"), elsewhere); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Assert.Skip("Symbolic links cannot be created here."); }
        var res = Salvage.Run(archive, dest, null, new SalvageOptions { Overwrite = OverwriteMode.Overwrite }, Ct);
        Assert.Equal(1, res.FilesRecovered);
        Assert.Null(new FileInfo(Path.Combine(dest, "f.txt")).LinkTarget);
        Assert.Equal("new", File.ReadAllText(Path.Combine(dest, "f.txt")));
        Assert.Equal("not to be touched", File.ReadAllText(elsewhere));
        Assert.Contains(res.Warnings, w => w == Extractor.LinkReplaced("f.txt"));
    }

    [Fact]
    public void AChildOfARenamedFolderNeverTakesAnotherEntrysOwnName()
    {
        using var t = new TempDir();
        string dest = P(t, "out");
        string Own(string rel) => Path.Combine([dest, .. rel.Split('/')]);
        var own = new[] { "x", "x/AB.txt", "x/Ab.txt", "x/ab (2).txt" }.Select(Own).ToList();
        var plan = new TargetNames(dest, StringComparer.OrdinalIgnoreCase, own, null);
        var targets = own.Select(o => plan.Plan(o, false, OverwriteMode.Rename).Path!).ToList();
        Assert.Equal([Own("x"), Own("x (2)/AB.txt"), Own("x (2)/Ab (3).txt"), Own("x (2)/ab (2).txt")], targets);
    }

    [Fact]
    public void AnExistingFileWithThePartNameIsNeverDeleted()
    {
        using var s = new GuardedExtractorTests.Setup();
        Directory.CreateDirectory(s.Out);
        string squatter = s.At("a.txt.osmium-part-000000");
        File.WriteAllText(squatter, "someone else's");
        GuardedExtractor.PartNameOverride = target => target + ".osmium-part-000000";
        try
        {
            var r = s.Extract([MemoryEntry.File("a.txt", "new")]);
            Assert.Equal(1, r.FilesFailed);
        }
        finally
        {
            GuardedExtractor.PartNameOverride = null;
        }
        Assert.Equal("someone else's", File.ReadAllText(squatter));
    }

    /// <summary>A destination two levels below an existing folder whose second level cannot be made (no file system
    /// takes a 300-character name).</summary>
    private static (string First, string Destination) TwoMissingLevels(TempDir t) =>
        (P(t, "new"), P(t, "new", new string('x', 300)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailurePartwayDownTheDestinationRemovesOnlyTheLevelsThisRunMade(bool madeByAnother)
    {
        using var t = new TempDir();
        string archive = Write(P(t, "a.osa"), [("f.txt", Data("x"))]);
        var (first, dest) = TwoMissingLevels(t);
        if (madeByAnother) Extractor.BeforeFolderOverride = d => { if (d == first) Directory.CreateDirectory(d); };
        try
        {
            Assert.True(Record.Exception(() => Extract(archive, dest)) is IOException or UnauthorizedAccessException);
        }
        finally
        {
            Extractor.BeforeFolderOverride = null;
        }
        // Made by this run: removed again. Made by another program meanwhile: theirs, and kept.
        Assert.Equal(madeByAnother, Directory.Exists(first));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailurePartwayDownTheDestinationOfAnotherFormatRemovesOnlyTheLevelsThisRunMade(bool madeByAnother)
    {
        using var s = new GuardedExtractorTests.Setup();
        var (first, dest) = TwoMissingLevels(s.T);
        if (madeByAnother) Extractor.BeforeFolderOverride = d => { if (d == first) Directory.CreateDirectory(d); };
        try
        {
            using var source = new MemorySource(s.Archive, [MemoryEntry.File("f.txt", "x")]);
            Assert.True(Record.Exception(() => source.Extract(dest, new ArchiveExtractRequest(), null, Ct)) is IOException or UnauthorizedAccessException);
        }
        finally
        {
            Extractor.BeforeFolderOverride = null;
        }
        Assert.Equal(madeByAnother, Directory.Exists(first));
    }

    [Fact]
    public void AHardLinkToAFileSwappedForALinkIsRefused()
    {
        using var s = new GuardedExtractorTests.Setup();
        string a = s.At("dir", "a.txt");
        bool swapped = false;
        var swap = MemoryEntry.File("between.txt", "between") with
        {
            OnRead = _ =>
            {
                if (swapped) return;
                swapped = true;
                File.Delete(a);
                File.CreateSymbolicLink(a, s.Sentinel);
            },
        };
        ArchiveExtractResult r;
        try { r = s.Extract([MemoryEntry.File("dir/a.txt", "shared"), swap, MemoryEntry.HardLink("b.txt", "dir/a.txt")]); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Assert.Skip("Symbolic links cannot be created here."); return; }
        Assert.True(swapped);
        Assert.Equal(1, r.SkippedLinks);
        Assert.False(File.Exists(s.At("b.txt")));
        s.AssertNothingOutside();
    }

    [Fact]
    public void AHardLinkToAFileSwappedForAnotherFileIsRefused()
    {
        using var s = new GuardedExtractorTests.Setup();
        string a = s.At("dir", "a.txt");
        bool swapped = false;
        var swap = MemoryEntry.File("between.txt", "between") with
        {
            OnRead = _ =>
            {
                if (swapped) return;
                swapped = true;
                // Another regular file under the same name: no link anywhere, only its identity tells it apart. Made
                // before the first one goes, so the system cannot give it the same identity again.
                string other = s.T.Sub("other.txt");
                File.WriteAllText(other, "someone else's");
                File.Move(other, a, overwrite: true);
            },
        };
        var r = s.Extract([MemoryEntry.File("dir/a.txt", "shared"), swap, MemoryEntry.HardLink("b.txt", "dir/a.txt")]);
        Assert.True(swapped);
        Assert.Equal(1, r.SkippedLinks);
        Assert.False(File.Exists(s.At("b.txt")));
        Assert.Equal("someone else's", File.ReadAllText(a));
        s.AssertNothingOutside();
    }

    [Fact]
    public void AFolderEntryInAnotherCaseGetsItsTimeOnTheFolderMadeForAnEarlierFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "On Linux 'docs' and 'DOCS' are two folders.");
        using var s = new GuardedExtractorTests.Setup();
        var when = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        s.Extract([MemoryEntry.File("docs/a.txt", "a"), MemoryEntry.Folder("DOCS/") with { Modified = when }]);
        Assert.Equal(when, Directory.GetLastWriteTimeUtc(s.At("docs")));
    }
}
