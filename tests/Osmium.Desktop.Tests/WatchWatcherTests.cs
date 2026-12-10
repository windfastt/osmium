using Osmium.Desktop.Settings;
using Osmium.Desktop.Watch;

namespace Osmium.Desktop.Tests;

/// <summary>The watch folders' watchers with a fake clock, fake watchers and a fake folder listing: failures, the
/// retry back-off, the rescan after a failure, and changed settings.</summary>
public sealed class WatchWatcherTests : IDisposable
{
    private readonly string _root = TestFolder.Create("osm-watchers-");
    private readonly DateTime _old = new(2020, 5, 1, 8, 0, 0, DateTimeKind.Utc);
    private readonly FakeTimers _timers = new(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc));
    private readonly Dictionary<string, List<WatchedFile>> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FakeWatcher> _watchers = [];
    private readonly List<string> _log = [];
    private int _listings, _probes;
    private List<Action>? _deferred, _posted;
    private Func<WatchFolderConfig, IEnumerable<WatchedFile>>? _lister;
    private bool _keepLister;
    private Func<WatchFolderConfig, Exception?> _startFails = _ => null;
    private OsmiumSettings _settings = new();
    private Func<string, bool> _reachable = _ => true;

    public void Dispose() => TestFolder.Delete(_root);

    private sealed class FakeWatcher(WatchFolderConfig folder, Action<string> changed, Action<string> failed) : IDisposable
    {
        public WatchFolderConfig Folder { get; } = folder;
        public bool Disposed { get; private set; }
        public void Change(string path) => changed(path);
        public void Fail(string why) => failed(why);
        public void Dispose() => Disposed = true;
    }

    /// <summary>Timers on a clock that moves only when told; posted work runs at once.</summary>
    private sealed class FakeTimers(DateTime start)
    {
        private readonly List<(DateTime Due, Action Action, Box Handle)> _due = [];
        public DateTime Now { get; private set; } = start;
        public int Scheduled => _due.Count(d => !d.Handle.Disposed);

        public sealed class Box : IDisposable
        {
            public bool Disposed { get; private set; }
            public void Dispose() => Disposed = true;
        }

        public IDisposable After(TimeSpan delay, Action action)
        {
            var box = new Box();
            _due.Add((Now + delay, action, box));
            return box;
        }

        public void Advance(TimeSpan by)
        {
            var end = Now + by;
            while (true)
            {
                var next = _due.Where(d => !d.Handle.Disposed && d.Due <= end).OrderBy(d => d.Due).FirstOrDefault();
                if (next.Action is null) break;
                _due.Remove(next);
                Now = next.Due;
                next.Action();
            }
            Now = end;
        }
    }

    private WatchFolderConfig Folder(string name)
    {
        var c = new WatchFolderConfig { Path = Path.Combine(_root, name), SettleSeconds = 10 };
        Directory.CreateDirectory(c.Path);
        _files[c.Path] = [];
        return c;
    }

    private string Add(WatchFolderConfig c, string name, DateTime? times = null)
    {
        string path = Path.Combine(c.Path, name);
        var t = times ?? _timers.Now;
        _files[c.Path].RemoveAll(f => f.Path == path);
        _files[c.Path].Add(new WatchedFile(path, 100, t, t));
        return path;
    }

    /// <summary>A file's size and time by its full path, as the file system finds it under any spelling.</summary>
    private (long Size, DateTime Mtime)? Stat(string path) =>
        _files.Values.SelectMany(l => l).Where(f => f.Path == Path.GetFullPath(path)).Select(f => ((long Size, DateTime Mtime)?)(f.Size, f.Mtime)).FirstOrDefault();

    private (WatchFolderEngine Engine, WatchFolderWatchers Watchers) Start(params WatchFolderConfig[] folders) => Start(null, folders);

    private (WatchFolderEngine Engine, WatchFolderWatchers Watchers) Start(WatchRecords? records, params WatchFolderConfig[] folders)
    {
        _settings = new OsmiumSettings();
        _settings.Watch.Enabled = true;
        _settings.Watch.Folders.AddRange(folders);
        var engine = new WatchFolderEngine(() => _timers.Now, _ => { _probes++; return true; }) { Settings = () => _settings, FolderReachable = f => _reachable(f) };
        var host = new WatchHostParts
        {
            Clock = () => _timers.Now, After = _timers.After, Log = _log.Add,
            Post = a => { if (_posted is { } later) later.Add(a); else a(); },
            Background = a => { if (_deferred is { } later) later.Add(a); else a(); },
        };
        var watchers = new WatchFolderWatchers(engine, () => _settings, host,
            (cfg, changed, failed) =>
            {
                if (_startFails(cfg) is { } e) throw e;
                var w = new FakeWatcher(cfg, changed, failed);
                _watchers.Add(w);
                return w;
            },
            cfg =>
            {
                _listings++;
                var files = _files[cfg.Path].ToList();
                if (_lister is { } once) { if (!_keepLister) _lister = null; return once(cfg); }
                return files;
            }, Stat, records);
        watchers.Apply();
        return (engine, watchers);
    }

    private FakeWatcher Live(WatchFolderConfig c) => _watchers.Last(w => w.Folder.Path == c.Path && !w.Disposed);

    [Fact]
    public void AfterAFailureEveryFileTheWatcherMissedIsTakenEvenWithAnOldTime()
    {
        var a = Folder("a");
        Add(a, "there-before.txt", _old);
        var (engine, watchers) = Start(a);
        Live(a).Fail("Too many changes at once in directory");
        Assert.Equal("Not watching: Too many changes at once in directory", engine.StateOf(a).Text);
        Assert.Equal(0, watchers.Running);
        // The burst: copies keep the originals' old times, and their events were lost.
        for (int i = 0; i < 300; i++) Add(a, $"copied{i}.txt", _old);
        _timers.Advance(WatchFolderWatchers.FirstRetry);
        Assert.Equal(1, watchers.Running);
        Assert.Equal("Watching", engine.StateOf(a).Text);
        Assert.Equal(300, engine.PendingCount); // not the file that was there before
        _timers.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(300, engine.Tick(Stat).Count);
    }

    [Fact]
    public void AnotherFolderFailingDoesNotCancelThisFoldersRescan()
    {
        var a = Folder("a");
        var b = Folder("b");
        var (engine, _) = Start(a, b);
        Live(a).Fail("overflow");
        Add(a, "lost-a.txt", _old);
        _timers.Advance(TimeSpan.FromSeconds(1));
        Live(b).Fail("overflow");
        Add(b, "lost-b.txt", _old);
        _timers.Advance(TimeSpan.FromSeconds(5));
        _timers.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(["lost-a.txt", "lost-b.txt"], engine.Tick(Stat).Select(r => Path.GetFileName(r.Path)).Order());
    }

    [Fact]
    public void FailuresBeforeTheRetryCauseOneRescan()
    {
        var a = Folder("a");
        var (_, watchers) = Start(a);
        int listed = _listings;
        var first = Live(a);
        first.Fail("overflow");
        first.Fail("overflow"); // the same watcher again: already handled
        _timers.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, _timers.Scheduled);
        _timers.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, watchers.Running);
        Assert.Equal(listed + 1, _listings);
    }

    [Fact]
    public void AWatcherThatCannotStartIsTriedAgainWithAGrowingPauseAndItsReasonShows()
    {
        var a = Folder("a");
        bool broken = true;
        _startFails = _ => broken ? new IOException("The network path was not found") : null;
        var (engine, watchers) = Start(a);
        Assert.Equal("Not watching: The network path was not found", engine.StateOf(a).Text);
        var attempts = new List<DateTime>();
        var start = _timers.Now;
        _startFails = _ => { attempts.Add(_timers.Now); return broken ? new IOException("The network path was not found") : null; };
        _timers.Advance(TimeSpan.FromMinutes(20));
        var gaps = attempts.Select(t => (t - start).TotalSeconds).ToList();
        Assert.Equal([2, 6, 14, 30, 62, 126, 254, 510, 810, 1110], gaps);
        broken = false;
        _timers.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, watchers.Running);
        Assert.Equal("Watching", engine.StateOf(a).Text);
    }

    [Fact]
    public void AFolderThatIsMissingIsLookedForAgainUntilItIsBack()
    {
        var a = Folder("a");
        Directory.Delete(a.Path);
        var (engine, watchers) = Start(a);
        Assert.Equal("Folder not found", engine.StateOf(a).Text);
        _timers.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, watchers.Running);
        Directory.CreateDirectory(a.Path);
        _timers.Advance(TimeSpan.FromSeconds(40));
        Assert.Equal(1, watchers.Running);
        Assert.Equal("Watching", engine.StateOf(a).Text);
    }

    [Fact]
    public void AWatcherThatRanLongWithoutFailingStartsItsBackOffAgain()
    {
        var a = Folder("a");
        Start(a);
        for (int i = 0; i < 4; i++)
        {
            Live(a).Fail("overflow");
            _timers.Advance(WatchFolderWatchers.RetryDelay(i));
        }
        _timers.Advance(WatchFolderWatchers.Stable);
        Live(a).Fail("overflow");
        _timers.Advance(WatchFolderWatchers.FirstRetry);
        Assert.False(Live(a).Disposed);
    }

    [Fact]
    public void ChangedOptionsKeepTheWatcherAndSubfoldersMakeItAgain()
    {
        var a = Folder("a");
        var (_, watchers) = Start(a);
        var first = Live(a);
        var edited = new WatchFolderConfig { Path = a.Path, Exclude = "*.log", Profile = ProfileName.Ultra };
        _settings = new OsmiumSettings();
        _settings.Watch.Enabled = true;
        _settings.Watch.Folders.Add(edited);
        watchers.Apply();
        Assert.Same(first, Live(a));
        edited = new WatchFolderConfig { Path = a.Path, IncludeSubfolders = false };
        _settings.Watch.Folders[0] = edited;
        watchers.Apply();
        Assert.True(first.Disposed);
        Assert.False(Live(a).Folder.IncludeSubfolders);
        _settings.Watch.Folders.Clear();
        watchers.Apply();
        Assert.Equal(0, watchers.Running);
    }

    [Fact]
    public void AFolderListedTwiceIsWatchedOnce()
    {
        var a = Folder("a");
        var twice = new WatchFolderConfig { Path = a.Path + Path.DirectorySeparatorChar };
        var (_, watchers) = Start(a, twice);
        Assert.Equal(1, watchers.Running);
        Assert.Single(_log, l => l.Contains("listed twice", StringComparison.Ordinal));
        watchers.Apply();
        Assert.Single(_log, l => l.Contains("listed twice", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ files that arrive while Osmium is closed

    private string RecordsFile => Path.Combine(_root, "watch.json");

    private void AddFile(WatchFolderConfig c, string name, DateTime mtime, DateTime ctime)
    {
        string path = Path.Combine(c.Path, name);
        _files[c.Path].RemoveAll(f => f.Path == path);
        _files[c.Path].Add(new WatchedFile(path, 100, mtime, ctime));
    }

    /// <summary>Osmium runs with <paramref name="c"/> watched for a minute, then stops.</summary>
    private void OneRun(WatchFolderConfig c, Action<WatchFolderEngine, WatchFolderWatchers>? during = null)
    {
        var (engine, watchers) = Start(new WatchRecords(RecordsFile), c);
        _timers.Advance(TimeSpan.FromMinutes(1));
        during?.Invoke(engine, watchers);
        watchers.Dispose();
        _timers.Advance(TimeSpan.FromHours(1)); // closed
    }

    [Fact]
    public void FilesThatArriveWhileOsmiumIsClosedAreTakenOnceWhenItStarts()
    {
        var a = Folder("a");
        Add(a, "there-before.txt", _old);
        OneRun(a); // the first run takes nothing that was there
        AddFile(a, "saved.txt", _timers.Now, _timers.Now);
        AddFile(a, "copied.txt", _old, _timers.Now);      // a copy keeps the original's time, not its creation time
        AddFile(a, "excluded.tmp", _timers.Now, _timers.Now);

        var (engine, watchers) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(2, engine.PendingCount);
        _timers.Advance(TimeSpan.FromSeconds(11));
        var ready = engine.Tick(Stat);
        Assert.Equal(["copied.txt", "saved.txt"], ready.Select(r => Path.GetFileName(r.Path)).Order());
        watchers.Dispose();

        // The next start takes none of them again.
        _timers.Advance(TimeSpan.FromHours(1));
        (engine, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public void AFileHandledJustBeforeOsmiumStoppedIsNotTakenAgain()
    {
        var a = Folder("a");
        var file = Path.Combine(a.Path, "report.pdf");
        File.WriteAllText(file, "x"); // Taken reads the real file's times
        var info = new FileInfo(file);
        AddFile(a, "report.pdf", info.LastWriteTimeUtc, info.CreationTimeUtc);
        _files[a.Path][^1] = _files[a.Path][^1] with { Size = info.Length };
        var records = new WatchRecords(RecordsFile);
        var (_, watchers) = Start(records, a);
        Live(a).Change(file);
        _timers.Advance(TimeSpan.FromSeconds(11));
        // Taken before the record was brought up to date (Osmium stopped before a checkpoint).
        var ready = new List<string>();
        watchers.Tick((_, p) => ready.Add(p));
        Assert.Single(ready);
        _timers.Advance(TimeSpan.FromSeconds(1)); // written soon after
        Assert.True(File.Exists(RecordsFile));
        // No orderly stop: the next start reads what was written.
        var (again, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(0, again.PendingCount);
    }

    [Fact]
    public void AFileStillSettlingWhenOsmiumStopsIsTakenWhenItStarts()
    {
        var a = Folder("a");
        OneRun(a, (engine, watchers) =>
        {
            var path = Add(a, "moved-in.txt", _old); // a move keeps both old times
            Live(a).Change(path);
            Assert.Equal(1, engine.PendingCount);
        });
        var (next, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(1, next.PendingCount);
    }

    [Fact]
    public void AFolderTurnedOffAndOnAgainTakesNothingThatArrivedMeanwhile()
    {
        var a = Folder("a");
        OneRun(a);
        var records = new WatchRecords(RecordsFile);
        var (_, watchers) = Start(records, a);
        _settings.Watch.Folders[0].Enabled = false;
        watchers.Apply();
        watchers.Dispose();
        AddFile(a, "while-off.txt", _timers.Now, _timers.Now);
        _timers.Advance(TimeSpan.FromMinutes(1));
        var (engine, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public void ARecordWithoutATimeStartsAfreshAndOneInTheFutureIsBroughtBackToNow()
    {
        var a = Folder("a");
        var b = Folder("b");
        string json = "{\"Folders\": [{\"Folder\": " + System.Text.Json.JsonSerializer.Serialize(a.Path) + "},"
            + " {\"Folder\": " + System.Text.Json.JsonSerializer.Serialize(b.Path) + ", \"Through\": \"2099-01-01T00:00:00Z\"}],"
            + " \"Waiting\": [\"x\", \"\", null, " + System.Text.Json.JsonSerializer.Serialize(Path.Combine(b.Path, "w.txt")) + "]}";
        File.WriteAllText(RecordsFile, json);
        var log = new List<string>();
        var records = new WatchRecords(RecordsFile, log.Add, () => _timers.Now);
        Assert.Null(records.Get(WatchFolderEngine.FolderKey(a.Path)));
        Assert.Equal(_timers.Now, records.Get(WatchFolderEngine.FolderKey(b.Path))!.Through);
        Assert.Equal(2, log.Count);
        Assert.Equal([Path.Combine(b.Path, "w.txt")], records.Waiting); // only full paths are kept

        // Each folder then starts without a failure: the one with no time takes nothing already there.
        AddFile(a, "old.txt", _old, _old);
        var (engine, _) = Start(records, a, b);
        Assert.Equal(0, engine.PendingCount);
        Assert.DoesNotContain(_log, l => l.Contains("could not be listed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASaveThatStartsWhileAnotherWritesEndsWithTheNewerRecords()
    {
        var a = Folder("a");
        string key = WatchFolderEngine.FolderKey(a.Path);
        var records = new WatchRecords(RecordsFile);
        records.Begin(key, _timers.Now);
        using var serialized = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var waiting = new TaskCompletionSource();
        int writes = 0;
        records.BeforeWrite = () =>
        {
            if (Interlocked.Increment(ref writes) != 1) return;
            serialized.Set();
            Assert.True(go.Wait(TimeSpan.FromSeconds(30)));
        };
        records.BeforeLock = () => { if (Volatile.Read(ref writes) >= 1) waiting.TrySetResult(); };
        var older = Task.Run(() => records.Save(), TestContext.Current.CancellationToken); // writes the older records
        Assert.True(serialized.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        records.Handled(new WatchHandled(Path.Combine(a.Path, "y.txt"), 1, _old, _timers.Now));
        var newer = Task.Run(() => records.Save(), TestContext.Current.CancellationToken);
        await Task.WhenAny(newer, waiting.Task);
        go.Set();
        await older.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await newer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.True(new WatchRecords(RecordsFile).WasHandled(Path.Combine(a.Path, "y.txt"), 1, _old));
    }

    [Fact]
    public void AFileTakenByALookThatIsStillRunningAtExitIsTakenAgainAtTheNextStart()
    {
        var a = Folder("a");
        OneRun(a);
        var (engine, watchers) = Start(new WatchRecords(RecordsFile), a);
        _timers.Advance(TimeSpan.FromMinutes(1));
        var path = Add(a, "moved-in.txt", _old); // both times old: only the waiting list brings it back
        Live(a).Change(path);
        _timers.Advance(TimeSpan.FromSeconds(11));
        _posted = [];
        bool made = false;
        watchers.Tick((_, _) => made = true); // the look ends, but its result never reaches the host's thread
        Assert.Equal(0, engine.PendingCount);
        watchers.Dispose();
        _posted = null;
        Assert.False(made);
        var (next, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(1, next.PendingCount);
    }

    [Fact]
    public void AFileWhoseJobCouldNotBeMadeWaitsAgainAndTheOthersAreStillTaken()
    {
        var a = Folder("a");
        var (engine, watchers) = Start(new WatchRecords(RecordsFile), a);
        foreach (var name in new[] { "1.txt", "2.txt", "3.txt" }) Live(a).Change(Add(a, name, _old));
        _timers.Advance(TimeSpan.FromSeconds(11));
        var made = new List<string>();
        watchers.Tick((_, p) =>
        {
            if (p.EndsWith("2.txt", StringComparison.Ordinal)) throw new IOException("The output folder could not be made");
            made.Add(Path.GetFileName(p));
        });
        Assert.Equal(["1.txt", "3.txt"], made.Order());
        Assert.Equal(1, engine.PendingCount); // tried again after twice the settle time
        _timers.Advance(TimeSpan.FromSeconds(21));
        watchers.Tick((_, p) => made.Add(Path.GetFileName(p)));
        Assert.Contains("2.txt", made);
    }

    /// <summary>A run in which the moved-in file X was still waiting when Osmium stopped; X's times are old.</summary>
    private (WatchFolderConfig Folder, string X) XWaitingAtExit()
    {
        var a = Folder("a");
        OneRun(a);
        string x = "";
        OneRun(a, (_, _) => Live(a).Change(x = Add(a, "moved-in.txt", _old)));
        return (a, x);
    }

    [Fact]
    public void AFolderThatIsMissingAtStartKeepsTheFilesThatWereWaiting()
    {
        var (a, _) = XWaitingAtExit();
        Directory.Delete(a.Path);
        var (_, watchers) = Start(new WatchRecords(RecordsFile), a);
        _timers.Advance(TimeSpan.FromMinutes(1)); // records brought up to date while it is missing
        watchers.Dispose();
        Directory.CreateDirectory(a.Path);
        var (next, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(1, next.PendingCount);
    }

    [Fact]
    public void AStopDuringTheFirstLookKeepsTheFilesThatWereWaiting()
    {
        var (a, _) = XWaitingAtExit();
        _deferred = []; // the first look has not ended
        var (_, watchers) = Start(new WatchRecords(RecordsFile), a);
        _timers.Advance(TimeSpan.FromMinutes(1));
        watchers.Dispose();
        _deferred = null;
        var (next, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(1, next.PendingCount);
    }

    [Fact]
    public void AFirstLookThatFailsIsTriedAgainAndHoldsTheRecordedTime()
    {
        var a = Folder("a");
        OneRun(a);
        string first = Add(a, "first.txt"), second = Add(a, "second.txt");
        Assert.True(string.CompareOrdinal(first, second) < 0);
        _lister = cfg => Failing(cfg, first);
        _keepLister = true; // every look fails
        var (engine, watchers) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(1, engine.PendingCount); // the look stopped after the first file
        _timers.Advance(TimeSpan.FromMinutes(1));
        watchers.Dispose();
        _keepLister = false;
        // The records were not moved past the file the look did not reach.
        _lister = cfg => Failing(cfg, first);
        var (next, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(1, next.PendingCount);
        _timers.Advance(WatchFolderWatchers.FirstRetry); // looked at again, in full
        Assert.Equal([first, second], next.PendingIn(WatchFolderEngine.FolderKey(a.Path)).Order());
    }

    [Fact]
    public void AnUnexpectedErrorWhileListingIsLoggedOnceWithItsFolderAndTheFolderIsLookedAtAgain()
    {
        var a = Folder("a");
        OneRun(a);
        string first = Add(a, "first.txt"), second = Add(a, "second.txt"); // arrived while Osmium was closed
        Assert.True(string.CompareOrdinal(first, second) < 0);
        _lister = cfg => Odd(cfg, first);
        var (engine, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Single(_log, l => l.Contains(a.Path, StringComparison.Ordinal) && l.Contains("an odd listing", StringComparison.Ordinal));
        Assert.Equal(1, engine.PendingCount); // the look stopped after the first file, and counts as failed
        _timers.Advance(WatchFolderWatchers.FirstRetry); // looked at again, in full
        Assert.Equal([first, second], engine.PendingIn(WatchFolderEngine.FolderKey(a.Path)).Order());
    }

    /// <summary>A look that lists <paramref name="first"/>, then meets an error no listing expects.</summary>
    private IEnumerable<WatchedFile> Odd(WatchFolderConfig cfg, string first)
    {
        yield return _files[cfg.Path].Single(f => f.Path == first);
        throw new InvalidOperationException("an odd listing");
    }

    /// <summary>A look that lists <paramref name="first"/>, then loses the folder.</summary>
    private IEnumerable<WatchedFile> Failing(WatchFolderConfig cfg, string first)
    {
        yield return _files[cfg.Path].Single(f => f.Path == first);
        throw new IOException("The network name is no longer available");
    }

    [Fact]
    public void AFileWhoseJobCanNeverBeMadeIsTriedLessAndLessOftenAndKeepsWaiting()
    {
        var a = Folder("a");
        var (engine, watchers) = Start(a);
        Live(a).Change(Add(a, "stuck.txt", _old));
        var attempts = new List<DateTime>();
        var start = _timers.Now;
        for (int i = 0; i < 3 * 3600; i++)
        {
            _timers.Advance(TimeSpan.FromSeconds(1));
            watchers.Tick((_, _) => { attempts.Add(_timers.Now); throw new IOException("Access to the output folder is denied"); });
        }
        var gaps = attempts.Zip(attempts.Skip(1), (x, y) => (y - x).TotalSeconds).ToList();
        Assert.Equal([20, 40, 80, 160, 320, 640, 1280, 2560, 3600], gaps.Take(9));
        Assert.All(gaps.Skip(8), g => Assert.Equal(3600, g));
        Assert.Equal(attempts.Count, _log.Count(l => l.Contains("stuck.txt", StringComparison.Ordinal)));
        Assert.True(attempts.Count <= 12);
        Assert.Equal(1, engine.PendingCount); // still waiting
        Assert.Equal(start.AddSeconds(10), attempts[0]);
    }

    // ------------------------------------------------------------------ nested folders that come and go

    private WatchFolderConfig Nested(WatchFolderConfig outer, string name)
    {
        var c = Folder(Path.Combine(Path.GetFileName(outer.Path), name));
        return c;
    }

    [Fact]
    public void AWaitingFileMovedToANestedFolderNotYetLookedAtIsTakenAfterTheNextStart()
    {
        var o = Folder("o");
        var sub = Nested(o, "sub");
        var (engine, watchers) = Start(new WatchRecords(RecordsFile), o);
        _timers.Advance(TimeSpan.FromMinutes(1));
        var x = Add(sub, "x.txt", _old);
        Live(o).Change(x);
        _settings.Watch.Folders.Add(sub);
        _deferred = []; // the nested folder's first look does not end
        watchers.Apply();
        _timers.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(engine.Tick(Stat)); // not settled; the file now belongs to the nested folder
        Assert.Equal([x], engine.PendingIn(WatchFolderEngine.FolderKey(sub.Path)));
        _timers.Advance(TimeSpan.FromMinutes(1)); // the outer folder's records are brought up to date
        watchers.Dispose();
        _deferred = null;
        _timers.Advance(TimeSpan.FromHours(1));

        var (next, again) = Start(new WatchRecords(RecordsFile), o, sub);
        Assert.Equal([x], next.PendingIn(WatchFolderEngine.FolderKey(sub.Path)));
        _timers.Advance(TimeSpan.FromSeconds(11));
        var taken = new List<string>();
        again.Tick((_, p) => taken.Add(p));
        Assert.Equal([x], taken);
    }

    [Fact]
    public void AWaitingFileOfANestedFolderThatIsRemovedIsTakenByTheOuterFolderAfterTheNextStart()
    {
        var o = Folder("o");
        var sub = Nested(o, "sub");
        var (_, watchers) = Start(new WatchRecords(RecordsFile), o, sub);
        _timers.Advance(TimeSpan.FromMinutes(1));
        var x = Add(sub, "x.txt", _old);
        Live(sub).Change(x);
        _settings.Watch.Folders.Remove(sub);
        watchers.Apply();
        watchers.Dispose(); // before any look at the waiting files
        _timers.Advance(TimeSpan.FromHours(1));

        var (next, _) = Start(new WatchRecords(RecordsFile), o);
        Assert.Equal([x], next.PendingIn(WatchFolderEngine.FolderKey(o.Path)));
    }

    [Fact]
    public void AFileWaitingInANewFolderThatCouldNotBeListedIsTakenAfterTheNextStart()
    {
        var b = Folder("b");
        _lister = _ => throw new IOException("The network name is no longer available");
        var (_, watchers) = Start(new WatchRecords(RecordsFile), b);
        var y = Add(b, "y.txt", _old);
        Live(b).Change(y);
        watchers.Dispose();
        _timers.Advance(TimeSpan.FromHours(1));

        var (next, _) = Start(new WatchRecords(RecordsFile), b);
        Assert.Equal([y], next.PendingIn(WatchFolderEngine.FolderKey(b.Path)));
    }

    [Fact]
    public void AWaitingFileOfferedToTheOuterFolderAsANestedOneIsAddedGoesToTheNestedOne()
    {
        var o = Folder("o");
        var sub = Nested(o, "sub");
        var (_, watchers) = Start(new WatchRecords(RecordsFile), o);
        _timers.Advance(TimeSpan.FromMinutes(1));
        var x = Add(sub, "x.txt", _old);
        Live(o).Change(x);
        watchers.Dispose();
        _timers.Advance(TimeSpan.FromHours(1));

        _deferred = []; // the looks at start have not ended
        var (next, again) = Start(new WatchRecords(RecordsFile), o);
        _settings.Watch.Folders.Add(sub);
        again.Apply();
        var work = _deferred;
        _deferred = null;
        foreach (var w in work) w(); // the outer folder's look at x ends after the nested folder was added
        Assert.Equal([x], next.PendingIn(WatchFolderEngine.FolderKey(sub.Path)));
    }

    [Fact]
    public void AFileHandledWhileANestedFoldersFirstLookStillRunsIsNotTakenAgain()
    {
        var o = Folder("o");
        var sub = Nested(o, "sub");
        sub.SettleSeconds = 2;
        var (_, watchers) = Start(new WatchRecords(RecordsFile), o);
        _timers.Advance(TimeSpan.FromMinutes(1));
        var x = Add(sub, "x.txt");
        Live(o).Change(x);
        _settings.Watch.Folders.Add(sub);
        _deferred = [];
        watchers.Apply(); // the nested folder's first look does not end yet
        var firstLook = Assert.Single(_deferred);
        _deferred.Clear();
        _timers.Advance(TimeSpan.FromSeconds(3));
        var taken = new List<string>();
        watchers.Tick((_, p) => taken.Add(p));
        Assert.Single(_deferred).Invoke();
        Assert.Equal([x], taken);
        // Its watcher fails and starts again a while later, and the records are brought up to date meanwhile.
        _timers.Advance(TimeSpan.FromSeconds(40));
        Live(sub).Fail("overflow");
        _timers.Advance(TimeSpan.FromSeconds(30));
        _deferred = [];
        firstLook(); // ends now, and starts the folder's record from when its watcher first started; the next look
        watchers.Dispose(); // has not ended
        _deferred = null;
        _timers.Advance(TimeSpan.FromHours(1));

        var (next, _) = Start(new WatchRecords(RecordsFile), o, sub);
        Assert.Equal(0, next.PendingCount);
    }

    [Fact]
    public void AFileReadyToTakeGoesToTheFolderThatHoldsItWhenTheJobIsMade()
    {
        var o = Folder("o");
        var sub = Nested(o, "sub");
        var other = Folder("other");
        var (engine, watchers) = Start(o, other);
        var x = Add(sub, "x.txt", _old);
        var y = Add(other, "y.txt", _old);
        Live(o).Change(x);
        Live(other).Change(y);
        _timers.Advance(TimeSpan.FromSeconds(11));
        var taken = new List<(string Folder, string Path)>();
        _posted = [];
        watchers.Tick((cfg, p) => taken.Add((cfg.Path, p))); // ready: both are held for their jobs
        // Before the jobs are made, a nested folder is added and the other folder is turned off.
        _settings.Watch.Folders.Add(sub);
        _settings.Watch.Folders[1].Enabled = false;
        var posted = _posted;
        _posted = null;
        watchers.Apply();
        foreach (var a in posted) a();
        Assert.Empty(taken);
        Assert.Equal(2, engine.PendingCount); // both wait again
        _timers.Advance(TimeSpan.FromSeconds(11));
        watchers.Tick((cfg, p) => taken.Add((cfg.Path, p)));
        Assert.Equal([(sub.Path, x)], taken); // taken by the nested folder; the other folder's file is not taken
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public void AFileHandledByTheOuterFolderIsNotTakenAgainByANestedFolderAddedRightAfter()
    {
        var o = Folder("o");
        o.SettleSeconds = 2;
        var sub = Nested(o, "sub");
        var (_, watchers) = Start(new WatchRecords(RecordsFile), o);
        _timers.Advance(TimeSpan.FromMinutes(1));
        var x = Add(sub, "x.txt");
        Live(o).Change(x);
        _timers.Advance(TimeSpan.FromSeconds(3));
        var taken = new List<string>();
        watchers.Tick((_, p) => taken.Add(p));
        Assert.Equal([x], taken);
        _settings.Watch.Folders.Add(sub);
        watchers.Apply(); // takes nothing already there
        watchers.Dispose();
        _timers.Advance(TimeSpan.FromHours(1));

        var (next, _) = Start(new WatchRecords(RecordsFile), o, sub);
        Assert.Equal(0, next.PendingCount);
    }

    [Fact]
    public async Task TheSaveAtExitWaitsForASaveThatStillWritesAndWritesWhatItCouldNot()
    {
        var a = Folder("a");
        var records = new WatchRecords(RecordsFile);
        records.Begin(WatchFolderEngine.FolderKey(a.Path), _timers.Now);
        Directory.CreateDirectory(RecordsFile); // the background save's write fails
        using var serialized = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var waiting = new TaskCompletionSource();
        int writes = 0;
        records.BeforeWrite = () =>
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                serialized.Set();
                Assert.True(go.Wait(TimeSpan.FromSeconds(30)));
            }
            else Directory.Delete(RecordsFile); // the save at exit can write
        };
        records.BeforeLock = () => { if (Volatile.Read(ref writes) >= 1) waiting.TrySetResult(); };
        var background = Task.Run(() => records.Save(), TestContext.Current.CancellationToken);
        Assert.True(serialized.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        var atExit = Task.Run(() => records.Save(WatchFolderWatchers.SaveWait), TestContext.Current.CancellationToken);
        await Task.WhenAny(atExit, waiting.Task);
        go.Set();
        await background.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await atExit.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.True(File.Exists(RecordsFile));
        Assert.NotNull(new WatchRecords(RecordsFile).Get(WatchFolderEngine.FolderKey(a.Path)));
    }

    [Fact]
    public void TooManyHandledFilesForgetTheOldestAFewAtATimeAndSaySoWhenOneIsStillNeeded()
    {
        var a = Folder("a");
        var log = new List<string>();
        var records = new WatchRecords(null, log.Add, () => _timers.Now, handledCap: 20);
        records.Begin(WatchFolderEngine.FolderKey(a.Path), _timers.Now);
        string File(int i) => Path.Combine(a.Path, $"{i}.txt");
        for (int i = 0; i < 21; i++) records.Handled(new WatchHandled(File(i), i, _old, _timers.Now.AddSeconds(i)));
        Assert.False(records.WasHandled(File(0), 0, _old)); // the two oldest go at once
        Assert.False(records.WasHandled(File(1), 1, _old));
        Assert.True(records.WasHandled(File(2), 2, _old));
        Assert.True(records.WasHandled(File(20), 20, _old));
        Assert.Single(log, l => l.Contains("2 were forgotten", StringComparison.Ordinal) && l.Contains("compressed a second time", StringComparison.Ordinal));
        records.Handled(new WatchHandled(File(21), 21, _old, _timers.Now.AddSeconds(21)));
        Assert.Single(log); // room was made for more than one
    }

    [Fact]
    public void AWaitingFileTheRecordsKeptStaysKeptWhenMoreWaitThanTheyHold()
    {
        var d1 = Folder("d1");
        var d2 = Folder("d2");
        d1.SettleSeconds = 2;
        d2.SettleSeconds = 60;
        var records = new WatchRecords(RecordsFile, null, () => _timers.Now, WatchRecords.MaxFiles, waitingCap: 2);
        var (_, watchers) = Start(records, d1, d2);
        _timers.Advance(TimeSpan.FromMinutes(1));
        var f = Add(d1, "f.txt", _old);
        Live(d1).Change(f);
        foreach (var name in new[] { "x.txt", "y.txt" }) Live(d2).Change(Add(d2, name, _old));
        _timers.Advance(TimeSpan.FromSeconds(30)); // f and x are kept as waiting, so the first folder's time moves on
        _posted = [];
        watchers.Tick((_, _) => { }); // f is ready, but its job is not made before Osmium stops
        watchers.Dispose();
        _posted = null;
        _timers.Advance(TimeSpan.FromHours(1));

        var (next, _) = Start(new WatchRecords(RecordsFile), d1, d2);
        Assert.Contains(f, next.PendingIn(WatchFolderEngine.FolderKey(d1.Path)));
    }

    [Fact]
    public void ANewerVersionOfAKeptFileStaysKeptWhenTheOlderOneIsHandedOver()
    {
        var a = Folder("a");
        var b = Folder("0"); // its files' paths sort before f's: new waiting files are kept in that order
        a.SettleSeconds = 2;
        b.SettleSeconds = 60;
        var records = new WatchRecords(RecordsFile, null, () => _timers.Now, WatchRecords.MaxFiles, waitingCap: 2);
        var (_, watchers) = Start(records, a, b);
        _timers.Advance(TimeSpan.FromMinutes(1));
        Live(b).Change(Add(b, "x.txt", _old));
        var f = Add(a, "f.txt", _old);
        Live(a).Change(f);
        _timers.Advance(TimeSpan.FromSeconds(30)); // x and f are kept as waiting
        _posted = [];
        var taken = new List<string>();
        watchers.Tick((_, p) => taken.Add(p)); // the first version of f is ready; its job is made a little later
        Live(b).Change(Add(b, "g.txt", _old));
        Add(a, "f.txt", _old.AddMinutes(1)); // meanwhile f changes again
        Live(a).Change(f);
        _timers.Advance(TimeSpan.FromSeconds(30)); // f is still kept, so the first folder's time moves on
        var posted = _posted;
        _posted = null;
        foreach (var work in posted) work();
        Assert.Equal([f], taken);
        _timers.Advance(TimeSpan.FromSeconds(2)); // the records are written soon after
        watchers.Dispose();
        _timers.Advance(TimeSpan.FromHours(1));

        var (next, again) = Start(new WatchRecords(RecordsFile), a, b);
        Assert.Contains(f, next.PendingIn(WatchFolderEngine.FolderKey(a.Path)));
        _timers.Advance(TimeSpan.FromSeconds(3));
        again.Tick((_, p) => taken.Add(p));
        Assert.Equal([f, f], taken); // the newer version, taken once
    }

    [Fact]
    public void AWaitingFileWhoseVersionWasHandledIsNotTakenAtStartButANewerOneIs()
    {
        var a = Folder("a");
        var f = Add(a, "f.txt", _old);
        var records = new WatchRecords(RecordsFile, null, () => _timers.Now);
        records.Handled(new WatchHandled(f, 100, _old, _timers.Now));
        records.SetWaiting([f]); // still listed when the records were written
        records.Save();
        var (same, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal(0, same.PendingCount);

        Add(a, "f.txt", _old.AddMinutes(1));
        var (newer, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal([f], newer.PendingIn(WatchFolderEngine.FolderKey(a.Path)));
    }

    [Fact]
    public void AHandledVersionStillListedAsWaitingIsRememberedUntilItIsOffered()
    {
        var a = Folder("a");
        var p = Add(a, "p.txt", _old);
        var records = new WatchRecords(RecordsFile, null, () => _timers.Now);
        records.Begin(WatchFolderEngine.FolderKey(a.Path), _timers.Now);
        records.Handled(new WatchHandled(p, 100, _old, _timers.Now));
        records.SetWaiting([p]); // written before the waiting files were brought up to date
        records.Save();
        _timers.Advance(TimeSpan.FromHours(1));

        _deferred = [];
        var (engine, _) = Start(new WatchRecords(RecordsFile), a);
        var (look, offer) = (_deferred[0], _deferred[1]); // the folder's look and the offer of p, in that order
        _deferred = null;
        look();
        _timers.Advance(WatchFolderWatchers.CheckpointEvery); // the records are brought up to date before p is offered
        offer();
        Assert.Equal(0, engine.PendingCount);
    }

    // ------------------------------------------------------------------ a folder that is away for a while

    [Fact]
    public void AWaitingFileOfAFolderThatIsAwayForAWhileKeepsWaiting()
    {
        var a = Folder("a");
        var (engine, watchers) = Start(new WatchRecords(RecordsFile), a);
        _timers.Advance(TimeSpan.FromMinutes(1));
        var f = Add(a, "f.txt", _old);
        Live(a).Change(f);
        var there = _files[a.Path].ToList();
        _files[a.Path].Clear(); // the network folder is away
        _reachable = _ => false;
        _timers.Advance(TimeSpan.FromSeconds(11));
        var taken = new List<string>();
        watchers.Tick((_, p) => taken.Add(p));
        Assert.Empty(taken);
        Assert.Equal(1, engine.PendingCount);
        _files[a.Path].AddRange(there); // and back
        _reachable = _ => true;
        _timers.Advance(TimeSpan.FromSeconds(11));
        watchers.Tick((_, p) => taken.Add(p));
        Assert.Equal([f], taken);
    }

    [Fact]
    public void AFileDroppedAsGoneIsLookedAtAgainWhenTheFolderIsListedAfterAFailure()
    {
        var a = Folder("a");
        var f = Add(a, "f.txt", _old);
        var (engine, watchers) = Start(a); // f is in the first listing
        Live(a).Change(f);
        var there = _files[a.Path].ToList();
        _files[a.Path].Clear();
        _timers.Advance(TimeSpan.FromSeconds(11));
        watchers.Tick((_, _) => { });
        Assert.Equal(0, engine.PendingCount); // the folder is there, so f is gone
        _files[a.Path].AddRange(there); // f comes back as it was, and its event is lost
        Live(a).Fail("overflow");
        _timers.Advance(WatchFolderWatchers.FirstRetry);
        Assert.Equal([f], engine.PendingIn(WatchFolderEngine.FolderKey(a.Path)));
    }

    [Fact]
    public void AFileDroppedAsGoneWhileTheFolderIsListedIsLookedAtAgainLater()
    {
        var a = Folder("a");
        var f = Add(a, "f.txt", _old);
        var (engine, _) = Start(a); // f is in the first listing
        Live(a).Change(f);
        Live(a).Fail("overflow");
        _deferred = [];
        _timers.Advance(WatchFolderWatchers.FirstRetry); // the watcher is back; the folder is listed again
        var relist = Assert.Single(_deferred);
        _deferred = null;
        _posted = [];
        relist(); // the listing finds f, but its result has not reached the host's thread yet
        var listed = _posted;
        _posted = null;
        var there = _files[a.Path].ToList();
        _files[a.Path].Clear();
        _timers.Advance(TimeSpan.FromSeconds(11));
        Assert.Empty(engine.Tick(Stat)); // f is gone
        foreach (var work in listed) work();
        _files[a.Path].AddRange(there); // f comes back as it was, and its event is lost
        Live(a).Fail("overflow");
        _timers.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal([f], engine.PendingIn(WatchFolderEngine.FolderKey(a.Path)));
    }

    [Fact]
    public void AFolderThatIsADriveRootTakesItsFilesAndLooksAgainAtOneDroppedAsGone()
    {
        // The root of the drive the tests run on ("/" on Linux, such as "C:\" on Windows): its path ends in a separator.
        var r = new WatchFolderConfig { Path = Path.GetPathRoot(Path.GetFullPath(_root))!, SettleSeconds = 10 };
        _files[r.Path] = [];
        var f = Add(r, "osmium-watch-test.txt", _old); // not written to disk: the listing and the file's times are fakes
        Assert.Same(r, WatchFolderEngine.MostSpecific([r], f));
        var (engine, _) = Start(r); // f is in the first listing
        Live(r).Change(f);
        Assert.Equal(1, engine.PendingCount);
        var there = _files[r.Path].ToList();
        _files[r.Path].Clear();
        _timers.Advance(TimeSpan.FromSeconds(11));
        Assert.Empty(engine.Tick(Stat)); // f is gone
        _files[r.Path].AddRange(there); // f comes back as it was, and its event is lost
        Live(r).Fail("overflow");
        _timers.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal([f], engine.PendingIn(WatchFolderEngine.FolderKey(r.Path)));
    }

    [Fact]
    public void AFileDroppedAsGoneUnderAnotherSpellingOfItsPathIsLookedAtAgain()
    {
        var a = Folder("a");
        var f = Add(a, "x.txt", _old);
        var (engine, _) = Start(a); // f is in the first listing
        Live(a).Change(Path.Combine(a.Path, "sub", "..", "x.txt")); // the event names it by another spelling
        Assert.Equal(1, engine.PendingCount);
        var there = _files[a.Path].ToList();
        _files[a.Path].Clear();
        _timers.Advance(TimeSpan.FromSeconds(11));
        Assert.Empty(engine.Tick(Stat)); // gone
        _files[a.Path].AddRange(there); // back as it was, and its event is lost
        Live(a).Fail("overflow");
        _timers.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal([f], engine.PendingIn(WatchFolderEngine.FolderKey(a.Path)));
    }

    [Theory]
    [InlineData("$Recycle.Bin", "a Recycle Bin")]
    [InlineData("System Volume Information", "System Volume Information")]
    public void AWatchFolderInsideARecycleBinFromTheSettingsIsNotWatchedAndSaysWhy(string system, string said)
    {
        // Given as a settings file saved by an earlier version, or edited by hand, would give it: never checked on adding.
        string root = Path.GetPathRoot(Path.GetFullPath(_root))!;
        var c = new WatchFolderConfig { Path = Path.Combine(root, system, "S-1-5-21-1"), SettleSeconds = 10 };
        _files[c.Path] = [];
        var f = Add(c, "$R0A1B2C.txt", _old);
        var (engine, _) = Start(c);
        Assert.DoesNotContain(_watchers, w => w.Folder.Path == c.Path);
        Assert.False(engine.Accepts(c, f));
        engine.Touch(c, f, 100, _old); // as an event would, had a watcher run
        Assert.Equal(0, engine.PendingCount);
        var state = engine.StateOf(c);
        Assert.Equal(WatchFolderStateKind.Error, state.Kind);
        Assert.Contains(said, state.Text, StringComparison.Ordinal);
        Assert.Contains("Remove it from the list of watch folders", state.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("$Recycle.Bin")]
    [InlineData("$RECYCLE.BIN")]
    [InlineData("RECYCLER")]
    [InlineData("Recycled")]
    [InlineData("System Volume Information")]
    public void AFolderThatIsADriveRootTakesNothingFromTheRecycleBinOrTheSystemsOwnFolders(string system)
    {
        var r = new WatchFolderConfig { Path = Path.GetPathRoot(Path.GetFullPath(_root))!, SettleSeconds = 10 };
        _files[r.Path] = [];
        // Deleting a file of a watched drive moves it there; taking it again would never end.
        var binned = Add(r, Path.Combine(system, "S-1-5-21-1000", "$R0A1B2C.txt"), _old);
        var kept = Add(r, "osmium-watch-test.txt", _old);
        Assert.False(new WatchFolderEngine().Accepts(r, binned));
        var (engine, _) = Start(r); // both are in the first listing
        Live(r).Change(binned);
        Live(r).Change(kept);
        Assert.Equal([kept], engine.PendingIn(WatchFolderEngine.FolderKey(r.Path)));
    }

    [Fact]
    public void AWaitingFileOfAFolderThatIsAwayAtStartIsOfferedAgainLater()
    {
        var a = Folder("a");
        var p = Add(a, "p.txt", _old);
        var records = new WatchRecords(RecordsFile, null, () => _timers.Now);
        records.Begin(WatchFolderEngine.FolderKey(a.Path), _timers.Now);
        records.SetWaiting([p]);
        records.Save();
        _timers.Advance(TimeSpan.FromHours(1));
        var there = _files[a.Path].ToList();
        _files[a.Path].Clear();
        _reachable = _ => false;
        var (_, watchers) = Start(new WatchRecords(RecordsFile), a);
        watchers.Dispose();
        _files[a.Path].AddRange(there);
        _reachable = _ => true;

        var (next, _) = Start(new WatchRecords(RecordsFile), a);
        Assert.Equal([p], next.PendingIn(WatchFolderEngine.FolderKey(a.Path)));
    }

    [Fact]
    public void AHostileRecordsFileIsCheckedBeforeUse()
    {
        File.WriteAllText(RecordsFile, "{ not json");
        var log = new List<string>();
        Assert.Null(new WatchRecords(RecordsFile, log.Add, () => _timers.Now).Get(_root));
        Assert.Contains(log, l => l.Contains("could not be read", StringComparison.Ordinal));
        using (var big = File.Create(RecordsFile)) big.SetLength(WatchRecords.MaxFileBytes + 1);
        log.Clear();
        Assert.Null(new WatchRecords(RecordsFile, log.Add, () => _timers.Now).Get(_root));
        Assert.Contains(log, l => l.Contains("too large", StringComparison.Ordinal));
    }

    [Fact]
    public void WaitingFilesAreLookedAtAwayFromTheHostsThreadOneLookAtATime()
    {
        var a = Folder("a");
        var (_, watchers) = Start(a);
        Live(a).Change(Add(a, "x.txt", _old));
        _timers.Advance(TimeSpan.FromSeconds(11));
        _deferred = [];
        var ready = new List<string>();
        watchers.Tick((_, p) => ready.Add(p));
        watchers.Tick((_, _) => throw new InvalidOperationException("a second look while one runs"));
        Assert.True(watchers.Ticking);
        Assert.Equal(0, _probes); // nothing was opened on the host's thread
        var work = Assert.Single(_deferred);
        _deferred = null;
        work();
        Assert.Equal(1, _probes);
        Assert.Equal("x.txt", Path.GetFileName(Assert.Single(ready)));
        Assert.False(watchers.Ticking);
    }

    [Fact]
    public void TheListingTakesOnlyFilesAWatchFolderMayTake()
    {
        var a = Folder("a");
        File.WriteAllText(Path.Combine(a.Path, "a.txt"), "x");
        Directory.CreateDirectory(Path.Combine(a.Path, "sub"));
        File.WriteAllText(Path.Combine(a.Path, "sub", "b.txt"), "x");
        Assert.Equal(["a.txt", "b.txt"], WatchFolderWatchers.ListFolder(a).Select(f => Path.GetFileName(f.Path)).Order());
        a.IncludeSubfolders = false;
        Assert.Equal(["a.txt"], WatchFolderWatchers.ListFolder(a).Select(f => Path.GetFileName(f.Path)));
    }

    [Fact]
    public void TheListingDoesNotGoIntoAHiddenSystemFolder()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("hidden system folders are a Windows attribute");
        var a = Folder("a");
        File.WriteAllText(Path.Combine(a.Path, "a.txt"), "x");
        string bin = Path.Combine(a.Path, "bin");
        string hiddenOnly = Path.Combine(a.Path, "hidden");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(hiddenOnly);
        File.WriteAllText(Path.Combine(bin, "b.txt"), "x");
        File.WriteAllText(Path.Combine(hiddenOnly, "c.txt"), "x");
        new DirectoryInfo(bin).Attributes |= FileAttributes.Hidden | FileAttributes.System;
        new DirectoryInfo(hiddenOnly).Attributes |= FileAttributes.Hidden;
        try
        {
            Assert.Equal(["a.txt", "c.txt"], WatchFolderWatchers.ListFolder(a).Select(f => Path.GetFileName(f.Path)).Order());
        }
        finally
        {
            new DirectoryInfo(bin).Attributes &= ~(FileAttributes.Hidden | FileAttributes.System);
            new DirectoryInfo(hiddenOnly).Attributes &= ~FileAttributes.Hidden;
        }
    }
}
