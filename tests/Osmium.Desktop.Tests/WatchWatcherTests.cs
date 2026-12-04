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
    private int _listings;
    private Func<WatchFolderConfig, Exception?> _startFails = _ => null;
    private OsmiumSettings _settings = new();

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

    private (long Size, DateTime Mtime)? Stat(string path) =>
        _files.Values.SelectMany(l => l).Where(f => f.Path == path).Select(f => ((long Size, DateTime Mtime)?)(f.Size, f.Mtime)).FirstOrDefault();

    private (WatchFolderEngine Engine, WatchFolderWatchers Watchers) Start(params WatchFolderConfig[] folders)
    {
        _settings = new OsmiumSettings();
        _settings.Watch.Enabled = true;
        _settings.Watch.Folders.AddRange(folders);
        var engine = new WatchFolderEngine(() => _timers.Now, _ => true) { Settings = () => _settings };
        var host = new WatchHostParts { Clock = () => _timers.Now, Post = a => a(), After = _timers.After, Background = a => a(), Log = _log.Add };
        var watchers = new WatchFolderWatchers(engine, () => _settings, host,
            (cfg, changed, failed) =>
            {
                if (_startFails(cfg) is { } e) throw e;
                var w = new FakeWatcher(cfg, changed, failed);
                _watchers.Add(w);
                return w;
            },
            cfg => { _listings++; return _files[cfg.Path].ToList(); }, Stat);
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
}
