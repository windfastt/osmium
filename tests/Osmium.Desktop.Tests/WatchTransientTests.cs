using Osmium.Desktop.Settings;
using Osmium.Desktop.Watch;

namespace Osmium.Desktop.Tests;

/// <summary>The watch-folder engine with a fake clock: Osmium's own files, busy paths, the encryption pause, versions,
/// casing, clock steps, nested folders and the output folder's name.</summary>
public class WatchTransientTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "osm-watch-tests");
    private DateTime _now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly DateTime _mtime = new(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc);

    private static WatchFolderConfig Folder(params string[] segments) =>
        new() { Path = Path.Combine([Root, .. segments]), SettleSeconds = 10 };

    private static string In(WatchFolderConfig c, params string[] segments) => Path.Combine([c.Path, .. segments]);

    private WatchFolderEngine Engine(OsmiumSettings? s = null, Func<string, bool>? busy = null, Func<string, bool>? probe = null) =>
        new(() => _now, probe ?? (_ => true)) { Settings = s is null ? null : () => s, IsBusy = busy };

    private static OsmiumSettings Watching(params WatchFolderConfig[] folders)
    {
        var s = new OsmiumSettings();
        s.Watch.Enabled = true;
        s.Watch.Folders.AddRange(folders);
        return s;
    }

    [Theory]
    [InlineData("a.txt.osmium-part-1a2b3c")]
    [InlineData("big.iso.partial-77")]
    [InlineData(".osmium-extract-0a1b2c")]
    [InlineData(".osmium-extract-0a1b2c/inner/x.txt")]
    public void OsmiumsOwnTransientFilesAreIgnoredWhateverExcludeSays(string relative)
    {
        var c = Folder("w");
        c.Exclude = "";
        var e = Engine();
        e.Touch(c, Path.Combine([c.Path, .. relative.Split('/')]), 10, _mtime);
        Assert.Equal(0, e.PendingCount);
        Assert.True(WatchFolderEngine.IsTransient(relative));
    }

    [Fact]
    public void BusyPathsAreIgnoredWhileAJobWritesThem()
    {
        var c = Folder("w");
        bool busy = true;
        var e = Engine(busy: p => busy && p.EndsWith("out.txt", StringComparison.Ordinal));
        e.Touch(c, In(c, "out.txt"), 10, _mtime);
        Assert.Equal(0, e.PendingCount);
        busy = false;
        e.Touch(c, In(c, "out.txt"), 10, _mtime);
        Assert.Equal(1, e.PendingCount);
        busy = true; // became busy while settling: dropped at the tick
        _now = _now.AddSeconds(11);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        Assert.Equal(0, e.PendingCount);
    }

    [Fact]
    public void WithEncryptionOnAFolderPausesVisiblyAndQueuesNothingUntilItIsOff()
    {
        var c = Folder("w");
        var s = Watching(c);
        s.Security.EncryptByDefault = true;
        var e = Engine(s);
        var announced = new List<string>();
        e.Paused += (folder, text) => announced.Add(folder + "|" + text);
        e.Touch(c, In(c, "a.txt"), 10, _mtime);
        Assert.Equal(0, e.PendingCount);
        var state = e.StateOf(c);
        Assert.Equal(WatchFolderStateKind.Paused, state.Kind);
        Assert.Equal("Paused: encryption is on, but this folder has no password", state.Text);
        e.Touch(c, In(c, "b.txt"), 10, _mtime);
        Assert.Single(announced); // once per folder per session

        s.Security.EncryptByDefault = false;
        Assert.NotEqual(WatchFolderStateKind.Paused, e.StateOf(c).Kind);
        e.Touch(c, In(c, "a.txt"), 10, _mtime);
        Assert.Equal(1, e.PendingCount);

        // Turned on while a file settles: the file is dropped, never compressed plain.
        s.Security.EncryptByDefault = true;
        _now = _now.AddSeconds(11);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        Assert.Equal(0, e.PendingCount);
    }

    [Fact]
    public void StateNamesOffAndErrors()
    {
        var c = Folder("w");
        var s = Watching(c);
        var e = Engine(s);
        Assert.Equal(WatchFolderStateKind.NotFound, e.StateOf(c).Kind);
        Directory.CreateDirectory(c.Path);
        try
        {
            Assert.Equal("Watching", e.StateOf(c).Text);
            e.ReportError(c.Path, "the network folder went away");
            Assert.Equal("Not watching: the network folder went away", e.StateOf(c).Text);
            e.ReportError(c.Path, null);
            Assert.Equal(WatchFolderStateKind.Watching, e.StateOf(c).Kind);
            c.Enabled = false;
            Assert.Equal(WatchFolderStateKind.Off, e.StateOf(c).Kind);
        }
        finally { Directory.Delete(c.Path, true); }
    }

    [Fact]
    public void ATimePreservingOverwriteOfACompressedVersionIsNotCompressedAgain()
    {
        var c = Folder("w");
        var e = Engine();
        var file = In(c, "doc.pdf");
        e.Touch(c, file, 10, _mtime);
        _now = _now.AddSeconds(11);
        Assert.Single(e.Tick(_ => (10, _mtime)));
        // A copy writes with today's time first, then restores the original time.
        e.Touch(c, file, 10, _now);
        e.Touch(c, file, 10, _mtime);
        Assert.Equal(0, e.PendingCount);
        _now = _now.AddSeconds(30);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        // A new version is taken.
        e.Touch(c, file, 11, _now);
        _now = _now.AddSeconds(11);
        var stamp = _now.AddSeconds(-11);
        Assert.Single(e.Tick(_ => (11, stamp)));
    }

    [Fact]
    public void ARenameThatChangesOnlyTheCaseKeepsTheNewName()
    {
        var c = Folder("w");
        var e = Engine();
        e.Touch(c, In(c, "draft.pdf"), 10, _mtime);
        e.Touch(c, In(c, "Draft.PDF"), 10, _mtime);
        _now = _now.AddSeconds(11);
        var ready = e.Tick(_ => (10, _mtime));
        Assert.Equal(In(c, "Draft.PDF"), Assert.Single(ready).Path);
    }

    [Fact]
    public void AClockThatStepsBackStillWaitsAWholeSettleTime()
    {
        var c = Folder("w");
        var e = Engine();
        e.Touch(c, In(c, "a.txt"), 10, _mtime);
        _now = _now.AddHours(-1);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        _now = _now.AddSeconds(5);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        _now = _now.AddSeconds(6);
        Assert.Single(e.Tick(_ => (10, _mtime)));
    }

    [Fact]
    public void AfterSleepEveryPendingFileWaitsAgain()
    {
        var c = Folder("w");
        var e = Engine();
        e.Touch(c, In(c, "a.txt"), 10, _mtime);
        _now = _now.AddSeconds(9);
        e.ResetSettle();
        _now = _now.AddSeconds(2);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        _now = _now.AddSeconds(9);
        Assert.Single(e.Tick(_ => (10, _mtime)));
    }

    [Fact]
    public void AGapInTheTicksLikeSleepRestartsTheWaitOfFilesTouchedBeforeIt()
    {
        var c = Folder("w");
        var e = Engine();
        e.Touch(c, In(c, "before.txt"), 10, _mtime);
        _now = _now.AddSeconds(5);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        _now = _now.AddHours(2); // the PC slept with the clock running on
        e.Touch(c, In(c, "after.txt"), 10, _mtime);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        _now = _now.AddSeconds(9);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        _now = _now.AddSeconds(2);
        Assert.Equal(2, e.Tick(_ => (10, _mtime)).Count);
    }

    [Fact]
    public void AnEventGoesToTheMostSpecificFolderAndADisabledChildStopsItsParent()
    {
        var parent = Folder("p");
        var child = Folder("p", "c");
        child.Profile = ProfileName.Ultra;
        var s = Watching(parent, child);
        var e = Engine(s);
        var file = In(child, "x.bin");
        e.Touch(parent, file, 10, _mtime); // the parent's watcher sees it too
        e.Touch(child, file, 10, _mtime);
        _now = _now.AddSeconds(11);
        var ready = Assert.Single(e.Tick(_ => (10, _mtime)));
        Assert.Same(child, ready.Config);

        child.Enabled = false;
        e.Touch(parent, In(child, "y.bin"), 10, _mtime);
        Assert.Equal(0, e.PendingCount);
        Assert.Same(child, WatchFolderEngine.MostSpecific(s.Watch.Folders, In(child, "y.bin")));
        // A sibling whose name starts like the parent's is not inside it.
        Assert.Null(WatchFolderEngine.MostSpecific([parent], Path.Combine(Root, "p-other", "z.bin")));
    }

    [Fact]
    public void ChangedFolderOptionsApplyToWaitingFilesAndToTheRunningWatcher()
    {
        // The watcher was made with the folder's old options; the settings are then replaced as a whole.
        var old = Folder("w");
        var settings = Watching(old);
        var e = new WatchFolderEngine(() => _now, _ => true) { Settings = () => settings };
        e.Touch(old, In(old, "a.txt"), 10, _mtime);
        e.Touch(old, In(old, "b.log"), 10, _mtime);
        var current = Folder("w");
        current.SettleSeconds = 30;
        current.Exclude = "*.log";
        current.Profile = ProfileName.Ultra;
        current.OutputSubfolder = "archives";
        settings = Watching(current);

        _now = _now.AddSeconds(11);
        Assert.Empty(e.Tick(_ => (10, _mtime))); // the new settle time
        _now = _now.AddSeconds(20);
        var ready = Assert.Single(e.Tick(_ => (10, _mtime)));
        Assert.Equal(In(current, "a.txt"), ready.Path);
        Assert.Same(current, ready.Config); // its profile and output folder are the new ones
        Assert.Equal(0, e.PendingCount);    // b.log is excluded now

        e.Touch(old, In(old, "c.log"), 10, _mtime); // the running watcher's event
        Assert.Equal(0, e.PendingCount);
    }

    [Fact]
    public void AFolderNamedRecycledIsAnOrdinaryFolderExceptAtTheRootOfADrive()
    {
        string root = Path.GetPathRoot(Path.GetFullPath(Root))!; // "/" here, such as "D:\" on Windows
        var e = Engine();
        // A user's own folders that happen to have those names.
        var art = new WatchFolderConfig { Path = Path.Combine(root, "Art", "Recycled"), SettleSeconds = 10 };
        Assert.True(e.Accepts(art, Path.Combine(art.Path, "a.txt")));
        var projects = new WatchFolderConfig { Path = Path.Combine(root, "Projects"), SettleSeconds = 10 };
        Assert.True(e.Accepts(projects, Path.Combine(projects.Path, "Recycled", "a.txt")));
        Assert.True(e.Accepts(projects, Path.Combine(projects.Path, "RECYCLER", "S-1", "a.txt")));
        // The old Recycle Bins sit directly below the root; the current one and System Volume Information anywhere.
        var drive = new WatchFolderConfig { Path = root, SettleSeconds = 10 };
        Assert.False(e.Accepts(drive, Path.Combine(root, "RECYCLER", "S-1", "a.txt")));
        Assert.False(e.Accepts(drive, Path.Combine(root, "Recycled", "a.txt")));
        Assert.False(e.Accepts(drive, Path.Combine(root, "x", "$Recycle.Bin", "a")));
        Assert.False(e.Accepts(projects, Path.Combine(projects.Path, "System Volume Information", "a")));
    }

    [Fact]
    public void AWatchFolderNamedRecycledTakesItsFilesAndADriveRootStillSkipsItsRecycleBins()
    {
        string root = Path.GetPathRoot(Path.GetFullPath(Root))!;
        var e = Engine();
        var recycled = new WatchFolderConfig { Path = Path.Combine(root, "Recycled"), SettleSeconds = 10 };
        Assert.True(e.Accepts(recycled, Path.Combine(recycled.Path, "a.txt")));
        Assert.True(e.Accepts(recycled, Path.Combine(recycled.Path, "RECYCLER", "a.txt")));
        var recycler = new WatchFolderConfig { Path = Path.Combine(root, "RECYCLER"), SettleSeconds = 10 };
        Assert.True(e.Accepts(recycler, Path.Combine(recycler.Path, "S-1", "a.txt")));
        Assert.False(e.Accepts(recycled, Path.Combine(recycled.Path, "$Recycle.Bin", "a.txt")));
        var drive = new WatchFolderConfig { Path = root, SettleSeconds = 10 };
        Assert.False(e.Accepts(drive, Path.Combine(root, "RECYCLER", "S-1", "a.txt")));
        Assert.False(e.Accepts(drive, Path.Combine(root, "$Recycle.Bin", "x")));
        Assert.False(e.Accepts(drive, Path.Combine(root, "System Volume Information", "x")));
        Assert.True(e.Accepts(drive, Path.Combine(root, "x", "Recycled", "a.txt")));
    }

    [Fact]
    public void AShareRootFolderNamedRecycledTakesItsFiles()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("a share's path is written with Windows' UNC form");
        var e = Engine();
        string share = Path.GetFullPath(@"\\nas\share");
        var recycled = new WatchFolderConfig { Path = Path.Combine(share, "Recycled"), SettleSeconds = 10 };
        Assert.True(e.Accepts(recycled, Path.Combine(recycled.Path, "a.txt")));
        var whole = new WatchFolderConfig { Path = share, SettleSeconds = 10 };
        Assert.False(e.Accepts(whole, Path.Combine(share, "RECYCLER", "S-1", "a.txt")));
        Assert.False(e.Accepts(whole, Path.Combine(share, "x", "$Recycle.Bin", "a.txt")));
    }

    [Fact]
    public void AFolderInARecycleBinOrSystemVolumeInformationIsRefusedAsAWatchFolder()
    {
        string root = Path.GetPathRoot(Path.GetFullPath(Root))!;
        foreach (var folder in new[] { Path.Combine(root, "$Recycle.Bin"), Path.Combine(root, "$RECYCLE.BIN", "S-1"), Path.Combine(root, "System Volume Information") })
        {
            var (refusal, warning) = WatchFolderEngine.CheckNew([], folder);
            Assert.Contains(folder.Contains("Volume", StringComparison.Ordinal) ? "System Volume Information" : "Recycle Bin", refusal, StringComparison.Ordinal);
            Assert.Contains(folder, refusal, StringComparison.Ordinal);
            Assert.Contains("Choose another folder", refusal, StringComparison.Ordinal);
            Assert.Null(warning);
            string? saved = WatchFolderEngine.CannotSave([new WatchFolderConfig { Path = folder }]);
            Assert.Contains(folder.Contains("Volume", StringComparison.Ordinal) ? "System Volume Information" : "Recycle Bin", saved, StringComparison.Ordinal);
            Assert.Contains("Remove it from the list of watch folders", saved, StringComparison.Ordinal);
        }
        Assert.Contains("is a Recycle Bin.", WatchFolderEngine.CheckNew([], Path.Combine(root, "$Recycle.Bin")).Refusal, StringComparison.Ordinal);
        Assert.Contains("is inside a Recycle Bin.", WatchFolderEngine.CheckNew([], Path.Combine(root, "$Recycle.Bin", "S-1")).Refusal, StringComparison.Ordinal);
        Assert.Contains("is Windows' System Volume Information folder.",
            WatchFolderEngine.CheckNew([], Path.Combine(root, "System Volume Information")).Refusal, StringComparison.Ordinal);
        Assert.Contains("is inside Windows' System Volume Information folder.",
            WatchFolderEngine.CheckNew([], Path.Combine(root, "System Volume Information", "x")).Refusal, StringComparison.Ordinal);
        Assert.Equal((null, null), WatchFolderEngine.CheckNew([], Path.Combine(root, "Recycled")));
        Assert.Null(WatchFolderEngine.CannotSave([new WatchFolderConfig { Path = Path.Combine(root, "Recycled") }]));
    }

    [Fact]
    public void ANewFolderInsideOrAroundAWatchedOneIsWarnedAboutAndAListedOneIsRefused()
    {
        var parent = Folder("p");
        var child = Folder("p", "c");
        var apart = WatchFolderEngine.CheckNew([parent], Path.Combine(Root, "p-other"));
        Assert.Null(apart.Refusal);
        Assert.Null(apart.Warning);
        var inside = WatchFolderEngine.CheckNew([parent], child.Path);
        Assert.Null(inside.Refusal);
        Assert.Contains(parent.Path, inside.Warning, StringComparison.Ordinal);
        Assert.Contains("inside", inside.Warning, StringComparison.Ordinal);
        var around = WatchFolderEngine.CheckNew([child], parent.Path);
        Assert.Null(around.Refusal);
        Assert.Contains(child.Path, around.Warning, StringComparison.Ordinal);
        parent.IncludeSubfolders = false; // its watcher does not look inside the child
        Assert.Null(WatchFolderEngine.CheckNew([parent], child.Path).Warning);
        var again = WatchFolderEngine.CheckNew([parent], parent.Path + Path.DirectorySeparatorChar);
        Assert.Contains("already", again.Refusal, StringComparison.Ordinal);
        Assert.Null(WatchFolderEngine.ListedTwice([parent, child]));
        Assert.Contains(parent.Path, WatchFolderEngine.ListedTwice([parent, child, Folder("p")]), StringComparison.Ordinal);
    }

    [Fact]
    public void AWaitingFileMovesToTheFolderThatOwnsItWhenANestedFolderIsRemovedOrAdded()
    {
        var parent = Folder("p");
        var child = Folder("p", "c");
        child.Profile = ProfileName.Ultra;
        var settings = Watching(parent, child);
        var e = new WatchFolderEngine(() => _now, _ => true) { Settings = () => settings };
        e.Touch(child, In(child, "x.docx"), 10, _mtime);
        settings = Watching(parent); // the nested folder is removed
        _now = _now.AddSeconds(11);
        Assert.Same(parent, Assert.Single(e.Tick(_ => (10, _mtime))).Config);

        e.Touch(parent, In(child, "y.docx"), 10, _mtime);
        settings = Watching(parent, child); // and added again
        _now = _now.AddSeconds(11);
        Assert.Same(child, Assert.Single(e.Tick(_ => (10, _mtime))).Config);
    }

    [Fact]
    public void AFolderRemovedFromTheSettingsDropsItsPendingFiles()
    {
        var c = Folder("w");
        var s = Watching(c);
        var e = Engine(s);
        e.Touch(c, In(c, "a.txt"), 10, _mtime);
        s.Watch.Folders.Clear();
        _now = _now.AddSeconds(11);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        Assert.Equal(0, e.PendingCount);
    }

    [Fact]
    public void ALockedFileIsTriedAgainSoonAfterItSettled()
    {
        var c = Folder("w");
        bool free = false;
        var e = Engine(probe: _ => free);
        e.Touch(c, In(c, "a.txt"), 10, _mtime);
        _now = _now.AddSeconds(11);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        free = true;
        _now = _now.AddSeconds(1);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        _now = _now.AddSeconds(1.5);
        Assert.Single(e.Tick(_ => (10, _mtime)));
    }

    [Fact]
    public void ThePendingListStaysBoundedOverManyFiles()
    {
        var c = Folder("w");
        var e = Engine();
        for (int i = 0; i < 60_000; i++) e.Touch(c, In(c, $"f{i}.txt"), 1, _mtime);
        _now = _now.AddSeconds(11);
        Assert.Equal(60_000, e.Tick(_ => (1, _mtime)).Count);
        Assert.True(e.DoneCount <= WatchFolderEngine.DoneCapacity);
        Assert.Equal(0, e.PendingCount);
    }

    /// <summary>Ticks every 5 s (never a sleep gap) until <paramref name="path"/> is ready, and returns what else was.</summary>
    private List<string> TickUntil(WatchFolderEngine e, string path, bool hold = false)
    {
        for (int i = 0; i < 1000; i++)
        {
            _now = _now.AddSeconds(5);
            var ready = e.Tick(_ => (1, _mtime), hold).Select(r => r.Path).ToList();
            if (ready.Contains(path)) return ready;
        }
        throw new InvalidOperationException(path + " never became ready");
    }

    [Fact]
    public void AFileRememberedAgainAfterAFailedJobIsNotForgottenBeforeOlderOnes()
    {
        var c = Folder("w");
        var e = new WatchFolderEngine(() => _now, _ => true) { DoneLimit = 3 };
        string a = In(c, "a.txt"), b = In(c, "b.txt"), d = In(c, "d.txt"), f = In(c, "f.txt");
        e.Touch(c, a, 1, _mtime);
        TickUntil(e, a, hold: true);
        Assert.Equal(1, e.Untake(a)); // no job could be made: a waits again and is forgotten meanwhile
        e.Touch(c, b, 1, _mtime);
        e.Touch(c, d, 1, _mtime);
        Assert.Equal([b, d], TickUntil(e, b).Order(StringComparer.Ordinal));
        Assert.Equal([a], TickUntil(e, a)); // remembered again, after b and d
        e.Touch(c, f, 1, _mtime);
        TickUntil(e, f);                     // one over the limit: the oldest, b, is forgotten
        Assert.Equal(3, e.DoneCount);
        e.Touch(c, a, 1, _mtime);
        Assert.Equal(0, e.PendingCount);     // a's version is still known: not compressed twice
        e.Touch(c, b, 1, _mtime);
        Assert.Equal(1, e.PendingCount);
    }

    [Fact]
    public void FailedAndReleasedFilesDoNotGrowTheMemoryOfCompressedVersions()
    {
        var c = Folder("w");
        var e = new WatchFolderEngine(() => _now, _ => true) { DoneLimit = 3 };
        string a = In(c, "a.txt");
        e.Touch(c, a, 1, _mtime);
        for (int i = 0; i < 400; i++)
        {
            TickUntil(e, a, hold: true);
            if (i % 2 == 0) e.Untake(a); else e.Release(a);
        }
        Assert.Equal(0, e.DoneCount);
        Assert.True(e.DoneOrderCount <= 100, $"the order queue holds {e.DoneOrderCount} entries for {e.DoneCount} versions");
    }

    [Theory]
    [InlineData("_osmium", "_osmium")]
    [InlineData("archives", "archives")]
    [InlineData("..", "_osmium")]
    [InlineData("a/b", "_osmium")]
    [InlineData("a\\b", "_osmium")]
    [InlineData("C:", "_osmium")]
    [InlineData("NUL", "_osmium")]
    [InlineData("com1.txt", "_osmium")]
    [InlineData("trailing.", "_osmium")]
    [InlineData("", "_osmium")]
    public void TheOutputFolderIsOnePlainRelativeName(string configured, string used) =>
        Assert.Equal(used, WatchFolderEngine.OutputSubfolderOf(new WatchFolderConfig { OutputSubfolder = configured }));

    [Theory]
    [InlineData("archives", "archives")]
    [InlineData("..", "_osmium")]
    [InlineData("../../escaped", "_osmium")]
    [InlineData("..\\..\\escaped", "_osmium")]
    [InlineData("C:\\escaped", "_osmium")]
    [InlineData("\\\\server\\share", "_osmium")]
    [InlineData("/escaped", "_osmium")]
    public void ArchivesOfAWatchFolderStayInsideItWhateverTheSettingsFileSays(string configured, string used)
    {
        var c = Folder("w");
        c.OutputSubfolder = configured;
        string folder = WatchFolderEngine.OutputFolderOf(c);
        Assert.Equal(Path.GetFullPath(Path.Combine(c.Path, used)), Path.GetFullPath(folder));
        Assert.Equal(Path.GetFullPath(c.Path), Path.GetFullPath(Path.GetDirectoryName(folder)!));
    }

    /// <summary>Both tray hosts build a watch folder's output folder through the engine: no other source file reads the
    /// raw setting (only the settings declare and fill it).</summary>
    [Fact]
    public void NoHostBuildsTheOutputFolderFromTheRawSetting()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Osmium.sln"))) root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Osmium.sln was not found");
        string[] allowed =
        [
            Path.Combine(root, "src", "Osmium.Desktop", "Settings", "OsmiumSettings.cs"),
            Path.Combine(root, "src", "Osmium.Desktop", "Settings", "SettingsNormalizer.cs"),
            Path.Combine(root, "src", "Osmium.Desktop", "Watch", "WatchFolderEngine.cs"),
        ];
        var readers = Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\.OutputSubfolder\b(?!Of)"))
            .Select(Path.GetFullPath).Except(allowed.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Empty(readers);
    }

    [Fact]
    public void TheSettleTimeHasAFloor()
    {
        var c = Folder("w");
        c.SettleSeconds = 0;
        var e = Engine();
        e.Touch(c, In(c, "a.txt"), 10, _mtime);
        _now = _now.AddSeconds(1);
        Assert.Empty(e.Tick(_ => (10, _mtime)));
        _now = _now.AddSeconds(1.5);
        Assert.Single(e.Tick(_ => (10, _mtime)));
    }
}

/// <summary>Osmium's own data folders, never taken by a watch folder that contains them (its history and log change
/// with every job, so a folder above them would never fall quiet).</summary>
[Collection(nameof(Serialization.AppPathsOverrideTests))]
public class WatchOwnDataTests
{
    private DateTime _now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly DateTime _mtime = new(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AFolderAboveOsmiumsDataTakesNeitherItsHistoryNorItsLogs()
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "osm-own-data-" + Guid.NewGuid().ToString("N")));
        string data = Path.Combine(parent, "osmium-data");
        try
        {
            AppPaths.Override = data;
            var c = new WatchFolderConfig { Path = parent, SettleSeconds = 10 };
            var e = new WatchFolderEngine(() => _now, _ => true);
            string history = Path.GetFullPath(AppPaths.HistoryFile);
            string log = Path.Combine(Path.GetFullPath(AppPaths.LogDir), "osmium.log");
            string settings = Path.GetFullPath(AppPaths.SettingsFile);
            string staged = Path.Combine(Path.GetFullPath(Osmium.Desktop.Archives.TempSession.DefaultRoot), "s1", "x.txt");
            string ordinary = Path.Combine(parent, "report.txt");
            foreach (var p in new[] { history, log, settings, staged })
            {
                Assert.False(e.Accepts(c, p), p);
                e.Touch(c, p, 10, _mtime);
            }
            e.Touch(c, ordinary, 10, _mtime);
            _now = _now.AddSeconds(11);
            Assert.Equal([ordinary], e.Tick(_ => (10, _mtime)).Select(t => t.Path));
        }
        finally { AppPaths.Override = null; }
    }

    [Fact]
    public void AFolderAtOrInsideOsmiumsDataIsRefusedAsAWatchFolderAndOneAboveItIsNot()
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "osm-own-data-" + Guid.NewGuid().ToString("N")));
        try
        {
            AppPaths.Override = Path.Combine(parent, "osmium-data");
            string[] refused =
            [
                AppPaths.Local, AppPaths.Roaming, Path.Combine(AppPaths.Local, "inbox"), AppPaths.LogDir,
                Osmium.Desktop.Archives.TempSession.DefaultRoot, Path.Combine(Osmium.Desktop.Archives.TempSession.DefaultKept, "k"),
            ];
            foreach (var folder in refused)
            {
                var (refusal, warning) = WatchFolderEngine.CheckNew([], folder);
                Assert.Contains("Osmium's own", refusal, StringComparison.Ordinal);
                Assert.Contains(folder, refusal, StringComparison.Ordinal);
                Assert.Null(warning);
                Assert.Contains("Choose another folder", refusal, StringComparison.Ordinal);
                string? saved = WatchFolderEngine.CannotSave([new WatchFolderConfig { Path = folder }]);
                Assert.Contains("Osmium's own", saved, StringComparison.Ordinal);
                Assert.Contains("Remove it from the list of watch folders", saved, StringComparison.Ordinal);
            }
            Assert.Contains("is one of Osmium's own data folders", WatchFolderEngine.CheckNew([], AppPaths.Local).Refusal, StringComparison.Ordinal);
            Assert.Contains("is inside one of Osmium's own data folders", WatchFolderEngine.CheckNew([], AppPaths.LogDir).Refusal, StringComparison.Ordinal);
            Assert.Equal((null, null), WatchFolderEngine.CheckNew([], parent));
            Assert.Null(WatchFolderEngine.CannotSave([new WatchFolderConfig { Path = parent }]));
            Assert.Equal((null, null), WatchFolderEngine.CheckNew([], Path.Combine(parent, "osmium-data-other")));
            var twice = new WatchFolderConfig { Path = parent };
            Assert.Contains("listed twice", WatchFolderEngine.CannotSave([twice, twice]), StringComparison.Ordinal);
        }
        finally { AppPaths.Override = null; }
    }
}
