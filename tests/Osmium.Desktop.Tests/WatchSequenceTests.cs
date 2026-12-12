using Osmium.Desktop.Settings;
using Osmium.Desktop.Watch;

namespace Osmium.Desktop.Tests;

/// <summary>
/// Seeded sequences over a fake clock and file system: folders (nested ones too) added, removed, turned off and on;
/// files written and deleted; listings that are slow or fail; watchers that fail or cannot start; jobs that cannot be
/// made; records brought up to date; exits and restarts, some soon after the start before. Every file that waited at an
/// exit is taken after a later start, unless it is gone or no folder that is on holds it; no version of a file is ever taken twice, and each is
/// taken by the folder that holds it.
/// </summary>
public sealed class WatchSequenceTests
{
    public static TheoryData<int> Seeds()
    {
        var seeds = new TheoryData<int>();
        for (int i = 0; i < 300; i++) seeds.Add(i);
        return seeds;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void WaitingFilesSurviveRestartsAndNoVersionIsTakenTwice(int seed)
    {
        var root = TestFolder.Create("osm-watch-seq-");
        try
        {
            var sim = new Sim(seed, root);
            sim.Run(steps: 300);
            Assert.True(sim.Violations.Count == 0,
                $"seed {seed}:\n" + string.Join("\n", sim.Violations) + "\nlast steps:\n" + string.Join("\n", sim.Steps.TakeLast(80)));
        }
        finally { TestFolder.Delete(root); }
    }

    public static TheoryData<int> BusySeeds()
    {
        var seeds = new TheoryData<int>();
        for (int i = 0; i < 20; i++) seeds.Add(i);
        return seeds;
    }

    /// <summary>All folders are watched; files arrive many at a time while one file below the outer folder never
    /// settles (another program keeps it open), and fewer handled versions are remembered than are taken.</summary>
    [Theory]
    [MemberData(nameof(BusySeeds))]
    public void AFileThatNeverSettlesDoesNotMakeOthersBeTakenTwice(int seed)
    {
        var root = TestFolder.Create("osm-watch-busy-");
        try
        {
            var sim = new Sim(seed, root, busy: true);
            sim.Run(steps: 400);
            Assert.True(sim.Violations.Count == 0,
                $"seed {seed}:\n" + string.Join("\n", sim.Violations) + "\nlast steps:\n" + string.Join("\n", sim.Steps.TakeLast(80)));
            Assert.True(sim.Taken > 2 * HandledCap, $"only {sim.Taken} files were taken");
        }
        finally { TestFolder.Delete(root); }
    }

    private const int HandledCap = 180;

    private sealed class FakeWatcher(WatchFolderConfig folder, Action<string> changed, Action<string> failed) : IDisposable
    {
        public WatchFolderConfig Folder { get; } = folder;
        public bool Disposed { get; private set; }
        public void Change(string path) => changed(path);
        public void Fail(string why) => failed(why);
        public void Dispose() => Disposed = true;
    }

    private sealed class Box : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class Sim
    {
        private readonly Random _rng;
        private readonly string _recordsFile;
        private readonly string[] _folders;
        private readonly string[] _files;
        private DateTime _now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        private long _order;
        private readonly List<(DateTime Due, long Order, Action Action, Box Box)> _timers = [];
        private readonly List<Action> _background = [];
        private readonly Queue<Action> _posted = new();
        private readonly Dictionary<string, (long Size, DateTime Mtime, DateTime Ctime)> _fs = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<FakeWatcher> _watchers = [];
        private readonly HashSet<(string Path, long Size)> _taken = [];
        // Files that waited at an exit and were not taken since.
        private readonly HashSet<string> _owed = new(StringComparer.OrdinalIgnoreCase);
        private List<WatchFolderConfig> _config = [];
        private OsmiumSettings _settings = new();
        private WatchFolderEngine _engine = null!;
        private WatchFolderWatchers _w = null!;
        private long _size;
        private bool _faults = true;

        public List<string> Violations { get; } = [];
        public List<string> Steps { get; } = [];

        private readonly bool _busy;
        private readonly string _locked;

        public int Taken => _taken.Count;

        public Sim(int seed, string root, bool busy = false)
        {
            _busy = busy;
            _rng = new Random(seed);
            _recordsFile = Path.Combine(root, "watch.json");
            _folders =
            [
                Path.Combine(root, "A"), Path.Combine(root, "A", "B"), Path.Combine(root, "A", "B", "C"), Path.Combine(root, "D"),
            ];
            foreach (var f in _folders) Directory.CreateDirectory(f);
            _locked = Path.Combine(_folders[0], "locked.txt");
            _files = _folders.SelectMany(f => Enumerable.Range(0, busy ? 60 : 3).Select(i => Path.Combine(f, $"f{i}.txt"))).ToArray();
            foreach (var f in _folders)
                if (busy) _config.Add(new WatchFolderConfig { Path = f, SettleSeconds = _rng.Next(2, 7) });
                else if (_rng.Next(2) == 0) _config.Add(NewFolder(f));
            Settle();
        }

        private WatchFolderConfig NewFolder(string path) =>
            new() { Path = path, SettleSeconds = _rng.Next(2, 7), IncludeSubfolders = _rng.Next(5) != 0 };

        /// <summary>The settings are replaced as a whole, as when they are saved.</summary>
        private void Settle()
        {
            _config = _config.Select(c => new WatchFolderConfig
            {
                Path = c.Path, Enabled = c.Enabled, SettleSeconds = c.SettleSeconds, IncludeSubfolders = c.IncludeSubfolders,
            }).ToList();
            var s = new OsmiumSettings();
            s.Watch.Enabled = true;
            s.Watch.Folders.AddRange(_config);
            _settings = s;
        }

        public void Run(int steps)
        {
            Start();
            for (int i = 0; i < steps && Violations.Count == 0; i++)
            {
                int pick = _rng.Next(100);
                if (pick < 25 && _busy) WriteMany();
                else if (pick < 25) Write(_files[_rng.Next(_files.Length)]);
                else if (pick < 30) Delete(_files[_rng.Next(_files.Length)]);
                else if (pick < 48) Advance(TimeSpan.FromMilliseconds(_rng.Next(200, 40_000)));
                else if (pick < 50) { if (!_busy) GoAwayOrComeBack(); }
                else if (pick < 63) { Steps.Add("tick"); _w.Tick(Take); }
                else if (pick < 85) RunOneInBackground(drain: _rng.Next(3) != 0);
                else if (pick < 89) FailAWatcher();
                else if (pick < 98) { if (!_busy) ChangeFolders(); }
                else ExitAndRestart();
                // The host's thread runs what was posted to it, or other things happen first (a look at the waiting
                // files has ended, but its result is not taken yet).
                if (_rng.Next(3) != 0) Drain();
                else if (_posted.Count > 0) Steps.Add($"{_posted.Count} posted wait");
            }
            if (Violations.Count == 0) ExitAndRestart(heal: true);
        }

        // ------------------------------------------------------------------ the host

        private IDisposable After(TimeSpan delay, Action action)
        {
            var box = new Box();
            _timers.Add((_now + delay, _order++, action, box));
            return box;
        }

        private void Advance(TimeSpan by)
        {
            if (_faults) Steps.Add($"advance {by.TotalSeconds:0.#} s");
            var end = _now + by;
            while (true)
            {
                var next = _timers.Where(t => !t.Box.Disposed && t.Due <= end).OrderBy(t => t.Due).ThenBy(t => t.Order).FirstOrDefault();
                if (next.Action is null) break;
                _timers.Remove(next);
                _now = next.Due;
                next.Action();
                Drain();
            }
            _now = end;
        }

        private void Drain()
        {
            while (_posted.TryDequeue(out var a)) a();
        }

        private void RunOneInBackground(bool drain)
        {
            if (_background.Count == 0) return;
            int i = _rng.Next(_background.Count);
            Steps.Add($"background {i} of {_background.Count}");
            var work = _background[i];
            _background.RemoveAt(i);
            work();
            if (drain) Drain();
        }

        private void Start()
        {
            Steps.Add("start");
            var records = new WatchRecords(_recordsFile, l => Steps.Add("log: " + l), () => _now, _busy ? HandledCap : WatchRecords.MaxFiles);
            _engine = new WatchFolderEngine(() => _now, p => p != _locked) { Settings = () => _settings, FolderReachable = f => !Away(f) };
            var host = new WatchHostParts
            {
                Clock = () => _now, After = After, Post = _posted.Enqueue, Background = _background.Add,
            };
            _w = new WatchFolderWatchers(_engine, () => _settings, host, Watch, List, Stat, records);
            _w.Apply();
            Drain();
        }

        // Top folders that are away for a while, as a network folder can be: nothing below them can be reached.
        private readonly HashSet<string> _away = new(StringComparer.OrdinalIgnoreCase);

        private bool Away(string path) =>
            _away.Any(a => string.Equals(path, a, StringComparison.OrdinalIgnoreCase) || path.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

        private void GoAwayOrComeBack()
        {
            var top = _rng.Next(2) == 0 ? _folders[0] : _folders[3];
            if (_away.Remove(top)) { Steps.Add($"{Name(top)} is back"); return; }
            _away.Add(top);
            Steps.Add($"{Name(top)} is away");
            foreach (var w in _watchers.Where(w => !w.Disposed && Away(w.Folder.Path)).ToList()) w.Fail("The network name is no longer available");
        }

        private IDisposable Watch(WatchFolderConfig cfg, Action<string> changed, Action<string> failed)
        {
            if (Away(cfg.Path)) throw new IOException("The network path was not found");
            if (_faults && _rng.Next(15) == 0) throw new IOException("The folder cannot be watched now");
            var w = new FakeWatcher(cfg, changed, failed);
            _watchers.Add(w);
            return w;
        }

        private IEnumerable<WatchedFile> List(WatchFolderConfig cfg)
        {
            if (Away(cfg.Path)) throw new IOException("The network path was not found");
            int failAfter = _faults && _rng.Next(4) == 0 ? _rng.Next(0, 4) : -1;
            var files = _fs.Where(f => Covers(cfg, f.Key)).OrderBy(f => f.Key, StringComparer.Ordinal)
                .Select(f => new WatchedFile(f.Key, f.Value.Size, f.Value.Mtime, f.Value.Ctime)).ToList();
            return Listing(files, failAfter);
        }

        private static IEnumerable<WatchedFile> Listing(List<WatchedFile> files, int failAfter)
        {
            for (int i = 0; i < files.Count; i++)
            {
                if (i == failAfter) throw new IOException("The network name is no longer available");
                yield return files[i];
            }
            if (failAfter >= files.Count) throw new IOException("The network name is no longer available");
        }

        private (long Size, DateTime Mtime)? Stat(string path) => !Away(path) && _fs.TryGetValue(path, out var f) ? (f.Size, f.Mtime) : null;

        private static bool Covers(WatchFolderConfig cfg, string path)
        {
            string folder = WatchFolderEngine.FolderKey(cfg.Path);
            if (!path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            return cfg.IncludeSubfolders || string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------ what happens

        private void Write(string path)
        {
            if (Away(path)) return;
            var ctime = _fs.TryGetValue(path, out var was) ? was.Ctime : _now;
            _fs[path] = (++_size, _now, ctime);
            Steps.Add($"write {Name(path)} as {_size}");
            foreach (var w in _watchers.Where(w => !w.Disposed && Covers(w.Folder, path)).ToList()) w.Change(path);
        }

        /// <summary>Many files of one folder arrive at once; the file another program keeps open changes too.</summary>
        private void WriteMany()
        {
            var folder = _folders[_rng.Next(_folders.Length)];
            var mine = _files.Where(f => Path.GetDirectoryName(f) == folder).ToList();
            int count = _rng.Next(1, 26);
            foreach (var path in mine.Skip(_rng.Next(mine.Count - count + 1)).Take(count).ToList()) Write(path);
            Write(_locked);
        }

        private void Delete(string path)
        {
            if (Away(path)) return;
            if (!_fs.Remove(path)) return;
            Steps.Add($"delete {Name(path)}");
            _owed.Remove(path);
        }

        private void FailAWatcher()
        {
            var live = _watchers.Where(w => !w.Disposed).ToList();
            if (live.Count == 0) return;
            var w = live[_rng.Next(live.Count)];
            Steps.Add($"watcher of {Name(w.Folder.Path)} fails");
            w.Fail("Too many changes at once in directory");
        }

        private void ChangeFolders()
        {
            var path = _folders[_rng.Next(_folders.Length)];
            var cfg = _config.FirstOrDefault(c => c.Path == path);
            if (cfg is null) { _config.Add(NewFolder(path)); Steps.Add($"add {Name(path)}"); }
            else if (_rng.Next(3) == 0) { _config.Remove(cfg); Steps.Add($"remove {Name(path)}"); }
            else { cfg.Enabled = !cfg.Enabled; Steps.Add($"{(cfg.Enabled ? "enable" : "disable")} {Name(path)}"); }
            Settle();
            _owed.RemoveWhere(p => !Owned(p)); // dropped when no folder that is on holds it
            _w.Apply();
        }

        private void Take(WatchFolderConfig cfg, string path)
        {
            if (_faults && _rng.Next(5) == 0) throw new IOException("No job could be made");
            // The version the engine took (the file may have changed or gone since).
            var version = _engine.HeldVersion(path);
            if (version is null) { Violations.Add($"{Name(path)} was taken without being held"); return; }
            Steps.Add($"take {Name(path)} {version.Value.Size} by {Name(cfg.Path)}");
            if (!_taken.Add((path, version.Value.Size))) Violations.Add($"{Name(path)} version {version.Value.Size} was taken twice");
            var owner = WatchFolderEngine.MostSpecific(_settings.Watch.Folders, path);
            if (!Owned(path) || !string.Equals(WatchFolderEngine.FolderKey(owner!.Path), WatchFolderEngine.FolderKey(cfg.Path), StringComparison.OrdinalIgnoreCase))
                Violations.Add($"{Name(path)} was taken by {Name(cfg.Path)}, not by a folder that is on, holds it and takes it");
            _owed.Remove(path);
        }

        /// <summary>Whether a folder that is on holds <paramref name="path"/> and takes it.</summary>
        private bool Owned(string path) =>
            WatchFolderEngine.MostSpecific(_settings.Watch.Folders, path) is { Enabled: true } owner && _engine.Accepts(owner, path);

        private void ExitAndRestart(bool heal = false)
        {
            // Sometimes a look at the waiting files has ended, but its result never reaches the host's thread.
            if (_rng.Next(3) == 0) RunOneInBackground(drain: false);
            var waiting = _engine.AllPending().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _owed.UnionWith(waiting.Where(p => _fs.ContainsKey(p) && p != _locked)); // one that is gone is dropped
            _owed.RemoveWhere(p => !Owned(p));
            Steps.Add("exit, waiting: " + string.Join(", ", waiting.Select(Name)));
            _w.Dispose();
            _timers.Clear();
            _background.Clear();
            _posted.Clear();
            // While Osmium is closed.
            for (int i = _rng.Next(4); i > 0; i--)
            {
                var path = _files[_rng.Next(_files.Length)];
                if (_rng.Next(3) == 0) Delete(path);
                else Write(path);
            }
            _now += TimeSpan.FromSeconds(_rng.Next(1, 3 * 3600));
            Start();
            if (!heal && _rng.Next(3) == 0) return; // the run goes on as before, and may end soon
            Heal();
            foreach (var path in _owed.Where(_fs.ContainsKey))
                Violations.Add($"{Name(path)} waited at an exit and was not taken after the restart");
            _owed.Clear();
        }

        /// <summary>Time passes with nothing failing: every look ends, and the waiting files are taken.</summary>
        private void Heal()
        {
            _faults = false;
            _away.Clear();
            for (int i = 0; i < 900; i++)
            {
                Advance(TimeSpan.FromSeconds(1));
                RunAll();
                _w.Tick(Take);
                RunAll();
            }
            _faults = true;
        }

        private void RunAll()
        {
            Drain();
            while (_background.Count > 0)
            {
                var work = _background[0];
                _background.RemoveAt(0);
                work();
                Drain();
            }
        }

        private string Name(string path) => Path.GetRelativePath(Path.GetDirectoryName(_recordsFile)!, path);
    }
}
