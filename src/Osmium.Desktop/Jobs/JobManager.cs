using System.Diagnostics;
using System.Text.Json;
using Osmium.Core.Archives;
using Osmium.Core.Container;
using Osmium.Core.Crypto;
using Osmium.Core.Distributed;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using Osmium.Core.Text;
using Osmium.Desktop.Serialization;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Jobs;

public enum JobKind { Compress, Extract, Test }
public enum JobState { Queued, Running, Paused, Completed, Failed, Canceled }

public sealed class JobRequest
{
    public JobKind Kind { get; set; }
    public List<string> Inputs { get; set; } = [];
    /// <summary>Archive path (compress: ".zip" makes a ZIP file, anything else an .osa archive) or destination folder
    /// (extract).</summary>
    public string Output { get; set; } = "";
    public string? Profile { get; set; }
    /// <summary>The password; the job drops it as soon as it starts (a retry asks again or uses the session cache).</summary>
    public string? Password { get; set; }
    public string? Pipeline { get; set; }
    /// <summary>Per-file patches from the Compress page / TuneDialog (job-layer rules).</summary>
    public List<Rule> Patches { get; set; } = [];
    public bool Overwrite { get; set; }
    public string? Name { get; set; }
    public string? Origin { get; set; }
    /// <summary>Extract: the archive paths to extract; a folder's path selects everything below it, a file's path only
    /// that file. Null or empty: everything (see <see cref="EntrySelection.Build(IReadOnlyList{string}, Func{string, bool})"/>).</summary>
    public List<string>? Include { get; set; }
    /// <summary>Extract: an archive folder whose contents go to the output root, keeping the structure below it;
    /// entries outside it are not extracted (see <see cref="EntrySelection.MapPath"/>). Null: paths as stored.</summary>
    public string? IncludeBase { get; set; }
    /// <summary>Extract here: extract into a staging folder inside <see cref="Output"/>, then move one top-level item up
    /// or give the folder the archive's name (<see cref="ExtractTarget"/>); never scatters files, never merges.</summary>
    public bool SmartFolder { get; set; }
}

/// <param name="BytesTotal">0 while the job runs means the total is unknown (rule 6 of IArchiveSource): BytesIn then
/// counts archive bytes read so far.</param>
/// <param name="Created">When the job was queued, in UTC.</param>
public sealed record JobSnapshot(
    Guid Id, string Name, JobKind Kind, JobState State, string Phase, double Fraction,
    long BytesIn, long BytesOut, long BytesTotal, TimeSpan Elapsed, TimeSpan? Eta, string? Detail,
    string? Error, string? Output, DateTime Created, IReadOnlyList<string> Log)
{
    public double Ratio => BytesIn == 0 ? 0 : (double)BytesOut / BytesIn;
    public bool IsActive => State is JobState.Queued or JobState.Running or JobState.Paused;
    /// <summary>
    /// For a compress job that ran with "move the originals to the Recycle Bin": how many inputs moved and how many
    /// stayed where they were. Null when the setting was off or the job did not get that far.
    /// </summary>
    public RecycleSummary? Recycle { get; init; }
    /// <summary>How many items the job did not take for a reason other than the user's choice: for an extract job the
    /// entries not on disk afterwards (damaged, unsafe name, link, unsupported, newer version), for a compress job the
    /// inputs left out (links not followed, unreadable, changed while read, cloud placeholders, missing).</summary>
    public int LeftOut { get; init; }
    /// <summary>One line per item counted in <see cref="LeftOut"/>, naming it and why (at most 200, then "and N more").</summary>
    public IReadOnlyList<string> LeftOutDetails { get; init; } = [];
    /// <summary>Extract and test jobs: files read completely whose format stores no checksum to check them with.</summary>
    public int Unverified { get; init; }
    /// <summary>How many warnings the archive's reader, the test or the build gave (each is in the log).</summary>
    public int Warnings { get; init; }
    /// <summary>Orders jobs by when they were queued, whatever the clock did (history first, then this session's).</summary>
    public long Sequence { get; init; }
    /// <summary>Whether Pause has an effect now: extraction and testing cannot stop in the middle, so a running extract
    /// or test job is not pausable (a queued one waits).</summary>
    public bool CanPause { get; init; } = true;
}

/// <summary>
/// How many inputs of a compress job moved to the Recycle Bin, how many stayed where they were, how many are no
/// longer in place although the Recycle Bin did not confirm holding them, and how many other items the Recycle Bin
/// operation affected although they were not to move (the job log names them).
/// </summary>
public sealed record RecycleSummary(int Moved, int Kept, int Gone = 0, int Others = 0)
{
    public override string ToString() =>
        $"{Moved} moved to the Recycle Bin, {Kept} kept"
        + (Gone > 0 ? $", {Gone} no longer in place and not confirmed in the Recycle Bin" : "")
        + (Others > 0 ? $", {Others} other item{(Others == 1 ? " affected, which was" : "s affected, which were")} not to move" : "");
}

/// <summary>A job that stopped on the user's answer (or a cancelled prompt): it ends Canceled with this message.</summary>
public sealed class JobStoppedException(string message) : OperationCanceledException(message);

/// <summary>Reports progress on the reporting thread, so no report can arrive after the job has finished.</summary>
internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

/// <summary>Sequential job queue used by the tray app. Thread-safe; the UI polls <see cref="Snapshot"/>.</summary>
public sealed class JobManager : IDisposable
{
    /// <summary>At most this many lines of what a job left out are kept with it (the rest are in its log).</summary>
    public const int MaxLeftOutLines = 200;

    /// <summary>How long after a job's end the paths it wrote still count as being written (change events trail).</summary>
    public static readonly TimeSpan BusyAfterEnd = TimeSpan.FromSeconds(60);

    private sealed class Job(JobRequest r, long seq)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public JobRequest Request { get; } = r;
        public long Seq { get; } = seq;
        public JobState State = JobState.Queued;
        public string Phase = "Queued";
        public double Fraction;
        public long In, Out, Total;
        public string? Detail, Error, Output;
        public DateTime Created = DateTime.UtcNow;
        public Stopwatch Clock = new();
        public PauseGate Gate { get; } = new();
        public CancellationTokenSource Cts { get; } = new();
        public List<string> Log { get; } = [];
        public RecycleSummary? Recycle;
        public int LeftOut, Unverified, Warnings;
        public IReadOnlyList<string> LeftOutDetails = [];
        public bool Planning, Unpausable;
        /// <summary>The file or folder this job writes (null: none); busy until <see cref="Ended"/> + <see cref="BusyAfterEnd"/>.</summary>
        public string? Writing;
        public DateTime? Ended;
        public bool Terminal => State is JobState.Completed or JobState.Failed or JobState.Canceled;

        public void Add(string line) { lock (Log) Log.Add(line); }
    }

    private readonly Func<OsmiumSettings> _settings;
    private readonly Func<RuleSet> _globalRules;
    private readonly IRecycler? _recycler;
    private readonly EncoderChoice? _encoders;
    private readonly List<Job> _jobs = [];
    private readonly object _lock = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _loop;
    private readonly string? _historyFile;
    private bool _pausedAll, _disposed;
    private long _seq;
    private ArchiveKeyCache? _jobKeys;

    public event Action<JobSnapshot>? JobFinished;

    /// <summary>Raised once, when the first job of this manager starts running (on the job loop's thread). The app logs
    /// the engine fingerprint here rather than at start: computing it chooses the encoders for the process, which must
    /// wait until the settings that choose them have been applied.</summary>
    public event Action? FirstJobStarting;
    private int _firstJobStarted;
    private readonly object _encoderLock = new();
    private volatile bool _encodersChosen;
    private string? _encoderNotice;

    /// <summary>
    /// Chooses the process's encoders from the setting and the crash marker, once; a call while the choice is being
    /// made waits until it is, and later calls do nothing. The first job calls it; so must anything that shows the
    /// engine fingerprint before a job ran (About), because reading the fingerprint fixes the encoders. A notice about
    /// a crash goes into the first job's warnings.
    /// </summary>
    public void ChooseEncoders()
    {
        if (_encoders is null || _encodersChosen) return;
        lock (_encoderLock)
        {
            if (_encodersChosen) return;
            try { _encoderNotice = _encoders.Apply(_settings().Compression.BuiltInEncodersOnly); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _encoderNotice = "the encoder choice could not be read: " + e.Message; }
            finally { _encodersChosen = true; }
        }
    }
    public event Action<bool>? BusyChanged;

    /// <summary>The password for an archive (its path); null cancels. Called on the job's thread, at most once per
    /// opening of the archive; after a wrong password it is called again (after <see cref="PasswordRejected"/>).</summary>
    public Func<string, string?>? PasswordPrompt { get; set; }

    /// <summary>The password given for this archive was wrong (its path): forget it and ask with the retry prompt.</summary>
    public Action<string>? PasswordRejected { get; set; }

    /// <summary>Asked from the job's thread: (archive, factor, bytes) — the archive expands to more than factor times
    /// its size, to bytes. True extracts it anyway; without an answer the job stops.</summary>
    public Func<string, double, long, bool>? ConfirmLargeExpansion { get; set; }

    /// <summary>Asked from the job's thread: (archive, needed bytes, limit bytes) — checking the password needs more
    /// memory than the Memory limit. True raises the limit for this archive only; the default stops the job.</summary>
    public Func<string, long, long, bool>? ConfirmLargeKeyMemory { get; set; }

    /// <summary>Asked from the job's thread: (archive, the question's body) — the archive is protected more weakly than
    /// any preset, or holds data outside its protected parts. True opens it with that one allowance; the default stops.</summary>
    public Func<string, string, bool>? ConfirmOpenAnyway { get; set; }

    /// <summary>Asked from the job's thread: (archive, the question's body) — checking the password takes more work than
    /// any preset. True checks it anyway for this archive; the default stops the job.</summary>
    public Func<string, string, bool>? ConfirmSlowKeyDerivation { get; set; }

    /// <summary>Reads the index of a written archive (path, password): what it holds, for moving the originals. Its key
    /// derivation may use the Memory limit setting, as the compression did, and the job's key cache.</summary>
    internal Func<string, Func<string?>, IReadOnlyList<ArchiveEntry>> ReadIndex { get; set; }

    /// <summary>Opens an archive for an extract or test job (tests count opens and hand in fake sources).</summary>
    internal Func<string, ArchiveOpenOptions, CancellationToken, IArchiveSource> OpenSource { get; set; } = ArchiveSources.Open;

    /// <summary>The free and total bytes of the volume a path lies on; null when unknown (tests replace it).</summary>
    internal Func<string, (long Free, long Total)?> VolumeSpace { get; set; } = DefaultVolumeSpace;

    /// <summary>Where Extract here records its staging folders (tests use their own file).</summary>
    internal Func<string> StagingFile { get; set; } = () => StagingRecords.DefaultFile;

    /// <summary>How long a canceled extract or test job may take to stop before it is given up (D18).</summary>
    internal TimeSpan WatchdogTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>UTC now, for the busy window after a job ends (tests use a fake clock).</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>The Memory limit setting, or the automatic budget: for compressing, and for checking passwords.</summary>
    internal static long MemoryBudget(OsmiumSettings s) =>
        s.Performance.MemoryLimitMiB > 0 ? (long)s.Performance.MemoryLimitMiB << 20 : MemoryBudgets.Default();

    private IReadOnlyList<ArchiveEntry> ReadIndexOf(string path, Func<string?> password)
    {
        using var archive = OsaReader.Open(path, new OsaOpenOptions { Password = password, KdfMemoryLimit = MemoryBudget(_settings()), KeyCache = _jobKeys });
        return archive.Entries;
    }

    /// <param name="recycler">Moves the originals of compress jobs to the Recycle Bin when the setting asks for it, and
    /// files an extraction replaces; without one, originals always stay.</param>
    /// <param name="encoders">Chooses the encoders when the first job starts (the setting and the crash marker);
    /// without one, the process's default applies.</param>
    public JobManager(Func<OsmiumSettings> settings, Func<RuleSet> globalRules, string? historyFile = null, IRecycler? recycler = null,
        EncoderChoice? encoders = null)
    {
        _encoders = encoders;
        _settings = settings;
        _globalRules = globalRules;
        _historyFile = historyFile;
        _recycler = recycler;
        ReadIndex = ReadIndexOf;
        LoadHistory();
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>What went wrong while the history was read (null: nothing); the tray logs it.</summary>
    public string? HistoryProblem { get; private set; }

    public bool AnyActive { get { lock (_lock) return _jobs.Any(j => !j.Terminal); } }
    public bool PausedAll => _pausedAll;

    /// <summary>Queues a job. Throws <see cref="InvalidOperationException"/> once Osmium is exiting.</summary>
    public Guid Enqueue(JobRequest r)
    {
        Job j;
        lock (_lock)
        {
            if (_disposed) throw new InvalidOperationException("Osmium is exiting; no new job starts.");
            j = new Job(r, ++_seq);
            _jobs.Add(j);
            if (_pausedAll) j.Gate.Pause();
        }
        _signal.Release();
        return j.Id;
    }

    /// <summary>Cheap snapshot for polling; job logs are omitted (use <see cref="GetLog"/>).</summary>
    public IReadOnlyList<JobSnapshot> Snapshot()
    {
        lock (_lock) return _jobs.Select(j => Snap(j, withLog: false)).ToList();
    }

    public IReadOnlyList<string> GetLog(Guid id)
    {
        var j = Find(id);
        if (j is null) return [];
        lock (j.Log) return j.Log.ToList();
    }

    /// <summary>
    /// Whether a running job writes <paramref name="path"/>, or wrote it less than <see cref="BusyAfterEnd"/> ago: the
    /// output folder of an extract job and everything below it, the output file of a compress job and its part files.
    /// Watch folders leave such paths alone.
    /// </summary>
    public bool IsBeingWritten(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        var now = Clock();
        lock (_lock)
            foreach (var j in _jobs)
            {
                if (j.Writing is not { } w) continue;
                if (j.Ended is { } end && now - end > BusyAfterEnd) continue;
                if (j.State == JobState.Queued) continue;
                if (string.Equals(full, w, StringComparison.OrdinalIgnoreCase) || StagingRecords.IsInside(full, w)) return true;
                // An archive's part files and temporary names sit beside it and start with its name.
                if (j.Request.Kind == JobKind.Compress && string.Equals(Path.GetDirectoryName(full), Path.GetDirectoryName(w), StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(full).StartsWith(Path.GetFileName(w), StringComparison.OrdinalIgnoreCase)) return true;
            }
        return false;
    }

    private static JobSnapshot Snap(Job j) => Snap(j, withLog: true);

    private static JobSnapshot Snap(Job j, bool withLog)
    {
        double f = double.IsFinite(j.Fraction) ? Math.Clamp(j.Fraction, 0, 1) : 0;
        TimeSpan? eta = null;
        // No time left while the planner tries candidates: its fraction says nothing about the build's length.
        if (j.State == JobState.Running && !j.Planning && f > 0.02 && f < 1 && j.Clock.Elapsed.TotalSeconds > 5)
            eta = TimeSpan.FromSeconds(j.Clock.Elapsed.TotalSeconds * (1 - f) / f);
        string name = j.Request.Name ?? (j.Request.Kind == JobKind.Compress ? Path.GetFileName(j.Request.Output) : Path.GetFileName(j.Request.Inputs.FirstOrDefault() ?? "?"));
        return new JobSnapshot(j.Id, name, j.Request.Kind, j.State, j.Phase, f, j.In, j.Out, j.Total, j.Clock.Elapsed, eta,
            j.Detail, j.Error, j.Output ?? j.Request.Output, j.Created, withLog ? LogCopy(j) : [])
        {
            Recycle = j.Recycle, LeftOut = j.LeftOut, LeftOutDetails = j.LeftOutDetails, Unverified = j.Unverified,
            Warnings = j.Warnings, Sequence = j.Seq, CanPause = !(j.Unpausable && j.State == JobState.Running),
        };
    }

    private static List<string> LogCopy(Job j)
    {
        lock (j.Log) return j.Log.ToList();
    }

    private Job? Find(Guid id) { lock (_lock) return _jobs.FirstOrDefault(j => j.Id == id); }

    // Every state and gate change happens under the lock, so a pause never lands between a job's dequeue and its start,
    // and a finished job's state is never overwritten.

    public void Pause(Guid id)
    {
        lock (_lock)
        {
            if (Find(id) is not { } j || j.Terminal) return;
            if (j.State == JobState.Running && j.Unpausable) return; // cannot stop in the middle: it says Running
            j.Gate.Pause();
            if (j.State == JobState.Running) j.State = JobState.Paused;
        }
    }

    public void Resume(Guid id)
    {
        lock (_lock)
        {
            if (Find(id) is not { } j || j.Terminal) return;
            j.Gate.Resume();
            if (j.State == JobState.Paused) j.State = JobState.Running;
        }
    }

    public void Cancel(Guid id)
    {
        lock (_lock)
        {
            if (Find(id) is not { } j || j.Terminal) return;
            j.Cts.Cancel();
            j.Gate.Resume();
            if (j.State == JobState.Queued) { j.State = JobState.Canceled; j.Phase = "Canceled"; j.Request.Password = null; }
        }
    }

    public void PauseAll()
    {
        lock (_lock)
        {
            _pausedAll = true;
            foreach (var j in _jobs.Where(j => !j.Terminal))
            {
                if (j.State == JobState.Running && j.Unpausable) continue;
                j.Gate.Pause();
                if (j.State == JobState.Running) j.State = JobState.Paused;
            }
        }
    }

    public void ResumeAll()
    {
        lock (_lock)
        {
            _pausedAll = false;
            foreach (var j in _jobs.Where(j => !j.Terminal))
            {
                j.Gate.Resume();
                if (j.State == JobState.Paused) j.State = JobState.Running;
            }
        }
    }

    public void ClearFinished()
    {
        List<Job> removed;
        lock (_lock)
        {
            removed = _jobs.Where(j => j.Terminal).ToList();
            _jobs.RemoveAll(j => j.Terminal);
        }
        foreach (var j in removed) j.Cts.Dispose();
        SaveHistory();
    }

    private async Task LoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            try { await _signal.WaitAsync(_shutdown.Token); } catch (OperationCanceledException) { return; }
            Job? next;
            lock (_lock) next = _jobs.FirstOrDefault(j => j.State == JobState.Queued);
            if (next is null) continue;
            // A subscriber or the history file that fails must not stop the queue.
            RaiseEach(BusyChanged, true, next);
            await RunAsync(next);
            if (_shutdown.IsCancellationRequested && !AnyActive) { RaiseEach(JobFinished, Snap(next), next); return; }
            RaiseEach(BusyChanged, AnyActive, next);
            if (AnyActive) _signal.Release();
            Raise(SaveHistory, next);
            RaiseEach(JobFinished, Snap(next), next);
        }
    }

    private static void Raise(Action a, Job j)
    {
        try { a(); }
        catch (Exception e) when (e is not OutOfMemoryException) { j.Add("warning: " + e.Message); }
    }

    /// <summary>Calls each subscriber on its own, so one that throws does not keep the others from hearing.</summary>
    private static void RaiseEach<T>(Action<T>? handlers, T value, Job j)
    {
        if (handlers is null) return;
        foreach (var h in handlers.GetInvocationList().Cast<Action<T>>()) Raise(() => h(value), j);
    }

    private async Task RunAsync(Job j)
    {
        if (Interlocked.Exchange(ref _firstJobStarted, 1) == 0)
        {
            // The encoders are chosen first: whatever reads the engine fingerprint (FirstJobStarting) fixes them.
            ChooseEncoders();
            if (Interlocked.Exchange(ref _encoderNotice, null) is { } notice) j.Add("warning: " + notice);
            try { FirstJobStarting?.Invoke(); }
            catch (Exception e) when (e is not OutOfMemoryException) { j.Add("warning: " + e.Message); }
        }
        // The password leaves the request at once: finished jobs, snapshots and history never hold it, and a retry
        // asks again or uses the session cache. It lives in this method only until the key is derived and used.
        string? password = j.Request.Password;
        j.Request.Password = null;
        lock (_lock)
        {
            if (j.Terminal) return; // canceled while queued
            j.Unpausable = j.Request.Kind is JobKind.Extract or JobKind.Test;
            j.State = j.Gate.IsPaused ? JobState.Paused : JobState.Running;
        }
        j.Clock.Start();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(j.Cts.Token, _shutdown.Token);
        var ct = linked.Token;
        using var keys = new ArchiveKeyCache();
        _jobKeys = keys;
        try
        {
            switch (j.Request.Kind)
            {
                case JobKind.Compress: await CompressAsync(j, password, keys, ct); break;
                default: await WithWatchdogAsync(j, () => Extract(j, password, ct, test: j.Request.Kind == JobKind.Test), ct); break;
            }
            password = null;
            lock (_lock) { j.State = JobState.Completed; j.Fraction = 1; j.Phase = "Done"; }
        }
        catch (OperationCanceledException e)
        {
            lock (_lock) { j.State = JobState.Canceled; j.Phase = "Canceled"; }
            if (e is JobStoppedException) { j.Error = e.Message; j.Add("stopped: " + e.Message); }
        }
        catch (Exception e)
        {
            lock (_lock) { j.State = JobState.Failed; j.Phase = "Failed"; }
            j.Error = e.Message;
            j.Add("error: " + e);
        }
        finally
        {
            password = null;
            _jobKeys = null;
            j.Clock.Stop();
            j.Planning = false;
            j.Ended = Clock();
            lock (_lock) j.Unpausable = false;
        }
    }

    /// <summary>Runs an extract or test operation on its own task. When the job is canceled and the operation has not
    /// returned within <see cref="WatchdogTimeout"/>, the job fails and the queue moves on; the abandoned operation is
    /// left to finish on its own (it can only remove its own partial file).</summary>
    private async Task WithWatchdogAsync(Job j, Action work, CancellationToken ct)
    {
        var op = Task.Run(work, CancellationToken.None);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (ct.Register(() => canceled.TrySetResult()))
        {
            if (await Task.WhenAny(op, canceled.Task) != op && await Task.WhenAny(op, Task.Delay(WatchdogTimeout, CancellationToken.None)) != op)
            {
                _ = op.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                string message = $"Stopped responding; canceled after {WatchdogTimeout.TotalSeconds:0} s";
                j.Add("error: " + message);
                throw new TimeoutException(message);
            }
        }
        await op;
    }

    /// <summary>The planner's thread count for these settings: Performance → Threads, or every logical processor.</summary>
    public static int PlanThreads(OsmiumSettings s) => s.Performance.Threads > 0 ? s.Performance.Threads : Environment.ProcessorCount;

    /// <summary>Translates settings + request into planner options (shared with the CLI semantics).</summary>
    public static PlanOptions BuildPlanOptions(OsmiumSettings s, JobRequest r, RuleSet globalRules, Action<string>? log)
    {
        var profile = Profile.ByName(r.Profile ?? s.Compression.Profile.ToString().ToLowerInvariant());
        if (s.Codecs.CmMemoryBits > 0) profile = profile with { CmMem = Math.Min(s.Codecs.CmMemoryBits, 24) };
        if (s.Experimental is { Enabled: true, CmAllModels: true }) profile = profile with { CmAllModels = true };
        if (s.Codecs.LzmaDictMiB > 0) profile = profile with { LzmaDict = (long)s.Codecs.LzmaDictMiB << 20 };
        if (s.Codecs.ZstdLevel > 0) profile = profile with { ZstdLevel = s.Codecs.ZstdLevel };
        if (s.Analysis.SampleWindows > 0) profile = profile with { SampleWindows = s.Analysis.SampleWindows };
        if (s.Analysis.MaxCandidates > 0) profile = profile with { MaxCandidates = s.Analysis.MaxCandidates };
        if (s.Analysis.SearchEvals >= 0) profile = profile with { SearchEvals = s.Analysis.SearchEvals };
        if (s.Analysis.RaceTopTwo) profile = profile with { RaceTopTwo = true };
        if (!s.Codecs.AllowCm) profile = profile with { AllowCm = false };

        var forbidCodecs = new List<string>();
        if (!s.Codecs.AllowPpmd) forbidCodecs.Add("ppmd");
        if (!s.Codecs.AllowLzma) forbidCodecs.Add("lzma");
        if (!s.Codecs.AllowZstd) forbidCodecs.Add("zstd");
        if (!s.Codecs.AllowBrotli) forbidCodecs.Add("brotli");
        if (!s.Codecs.AllowBzip2) forbidCodecs.Add("bzip2");
        var forbidFilters = new List<string>();
        if (!s.Filters.X86) forbidFilters.Add("x86");
        if (!s.Filters.Arm64) forbidFilters.Add("arm64");
        if (!s.Filters.Delta) forbidFilters.Add("delta");
        if (!s.Filters.Transpose) forbidFilters.Add("transpose");
        if (!s.Filters.Pcm) forbidFilters.Add("pcm16");
        if (!s.Filters.Image) forbidFilters.Add("image");
        if (!s.Filters.Text) forbidFilters.Add("text");

        var settingsRules = new RuleSet();
        if (forbidCodecs.Count + forbidFilters.Count > 0)
            settingsRules.Rules.Add(new Rule
            {
                Id = "settings-allowed-methods", Description = "Codec/filter switches from Settings",
                Match = new RuleMatch { Globs = ["**"] },
                Actions = new RuleActions { ForbidCodecs = [.. forbidCodecs], ForbidFilters = [.. forbidFilters] },
            });
        var job = new RuleSet { Rules = r.Patches }.AtLayer(RuleSet.LayerJob);
        settingsRules.AtLayer(RuleSet.LayerGlobal);
        var rules = RuleSet.Combine(RuleSet.BuiltIn(), globalRules, settingsRules, job);

        return new PlanOptions
        {
            Profile = profile,
            Rules = rules,
            Threads = PlanThreads(s),
            MemoryBudget = MemoryBudget(s),
            Dedup = s.Compression.Dedup switch { DedupSetting.Off => DedupMode.Off, DedupSetting.Files => DedupMode.Files, DedupSetting.Chunks => DedupMode.Chunks, _ => null },
            BlockCap = s.Compression.BlockSizeMiB > 0 ? (long)s.Compression.BlockSizeMiB << 20 : null,
            DecodeSpeedWeight = (int)s.Compression.DecodeSpeedWeight,
            AllowExperimental = s.Experimental.Enabled || profile.Experimental,
            ForcedPipeline = r.Pipeline,
            Log = log,
        };
    }

    /// <summary>Whether a compress job's output is a ZIP file (by its extension).</summary>
    public static bool IsZip(string output) => output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    public const string ZipPasswordRefused = "ZIP files made by Osmium are not encrypted; choose an .osa archive to use a password.";
    public const string ZipPipelineRefused = "Pipelines and patches apply to .osa archives only.";
    public const string EmptyPasswordRefused = "A password cannot be empty.";
    public const string NothingToCompress = "Nothing to compress: none of the files and folders could be read.";

    /// <summary>Checks a compress job's output before any work: not an existing file (unless it is to be replaced) and
    /// in a folder that exists and can be written.</summary>
    private static void CheckOutput(JobRequest r)
    {
        string output = Path.GetFullPath(r.Output);
        if (Directory.Exists(output)) throw new IOException($"{output} is a folder.");
        if (File.Exists(output) && !r.Overwrite) throw new IOException($"{output} already exists.");
        string dir = Path.GetDirectoryName(output)!;
        if (!Directory.Exists(dir)) throw new DirectoryNotFoundException($"The folder {dir} does not exist.");
        string probe = Path.Combine(dir, $".osmium-probe-{Guid.NewGuid():N}.tmp");
        try { using var _ = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (UnauthorizedAccessException) { throw new UnauthorizedAccessException($"Osmium cannot write to the folder {dir}."); }
    }

    private async Task CompressAsync(Job j, string? password, ArchiveKeyCache keys, CancellationToken ct)
    {
        var s = _settings();
        var r = j.Request;
        // Read once: the whole job uses the settings in effect when it started, and the originals move only if the
        // blocks were verified with exactly this value.
        bool verify = s.Compression.VerifyBlocks, recycle = s.Compression.RecycleOriginals;
        // An empty password must never reach the planner, which would take it for no encryption.
        if (password is { Length: 0 }) throw new ArgumentException(EmptyPasswordRefused);
        if (IsZip(r.Output))
        {
            if (password is not null) throw new InvalidOperationException(ZipPasswordRefused);
            if (r.Pipeline is not null || r.Patches.Count > 0) throw new InvalidOperationException(ZipPipelineRefused);
        }
        CheckOutput(r);
        j.Writing = Path.GetFullPath(r.Output);
        if (IsZip(r.Output)) { await CompressZipAsync(j, s, recycle, ct); return; }

        // The password protection of an encrypted archive, checked before anything is scanned, as the writer will check
        // it: a hand-edited setting out of range, or more memory than the Memory limit stops the job here, not after the
        // scan, the workers and the plan.
        var kdf = password is null ? null : s.Security.Kdf();
        bool padBlocks = kdf is not null && s.Security.PadBlocks();
        if (password is not null)
            ArchiveBuilder.CheckProtection(new BuildOptions { OutputPath = r.Output, Password = password, Kdf = kdf, PadBlocks = padBlocks, MemoryBudget = MemoryBudget(s) });
        j.Planning = true;
        j.Phase = "Scanning";
        var scan = Scanner.Scan(r.Inputs, new ScanOptions { Excludes = s.Compression.Excludes, IncludeHidden = s.Compression.IncludeHidden }, ct);
        if (scan.Files.Count == 0 && scan.Dirs.Count == 0) { LeftOutOfScan(j, scan, 0, []); throw new InvalidOperationException(NothingToCompress); }
        var po = BuildPlanOptions(s, r, _globalRules(), j.Add) with
        {
            Progress = (phase, f) => { j.Phase = phase; j.Fraction = 0.1 * f; },
        };

        Cluster? cluster = null;
        bool encrypted = password is not null;
        if (s.Cluster.UseWorkers && !string.IsNullOrWhiteSpace(s.Cluster.ClusterKey) && (!encrypted || s.Cluster.AllowEncryptedJobs))
        {
            try
            {
                j.Phase = "Connecting to workers";
                using var key = ClusterKey.Parse(s.Cluster.ClusterKey);
                var endpoints = new List<string>(s.Cluster.Workers);
                if (s.Cluster.Discovery) endpoints.AddRange((await Discovery.ProbeAsync(key, TimeSpan.FromSeconds(1.5), ct)).Select(w => w.Endpoint));
                cluster = await Cluster.ConnectAsync(endpoints, key, po.Threads, m => j.Add("cluster: " + m), ct);
                if (cluster.Nodes.Count > 0) po = po with { Trials = cluster.TrialRunner(new MemoryGate(po.MemoryBudget)) };
            }
            catch (Exception e) when (e is FormatException or IOException)
            {
                j.Add("cluster unavailable: " + e.Message);
            }
        }
        ArchivePlan plan;
        BuildResult result;
        try
        {
            plan = await new Planner(po).BuildAsync(scan, ct);
            j.Planning = false;
            j.Total = plan.TotalInput;
            lock (j.Log) j.Log.AddRange(plan.Groups.SelectMany(g => g.Explain));
            if (encrypted) j.Phase = "Preparing encryption…";
            result = await ArchiveBuilder.BuildAsync(plan, new BuildOptions
            {
                OutputPath = r.Output,
                Password = password,
                Kdf = kdf,
                PadBlocks = padBlocks,
                KeyCache = keys,
                VerifyBlocks = verify,
                Overwrite = r.Overwrite,
                Threads = po.Threads + (cluster?.RemoteSlots ?? 0),
                MemoryBudget = po.MemoryBudget,
                StorePlanLog = s.Compression.StorePlanLog,
                SpareCopies = s.Compression.SparePolicy(),
                Gate = j.Gate,
                Compressor = cluster is { Nodes.Count: > 0 }
                    ? cluster.BlockCompressor(shipSymmetric: s.Experimental is { Enabled: true, DistributeSymmetric: true })
                    : LocalBlockCompressor.Instance,
                Progress = p =>
                {
                    j.Phase = p.Phase;
                    j.Detail = p.Detail;
                    // Block bytes during the build (after dedup, with padding) mapped to file bytes, so Input never
                    // passes the total and the ratio uses the same bytes as at the end.
                    double done = p.BytesInTotal == 0 ? 1 : Math.Clamp((double)p.BytesIn / p.BytesInTotal, 0, 1);
                    j.In = (long)(plan.TotalInput * done);
                    j.Out = p.BytesOut;
                    j.Fraction = 0.1 + 0.9 * done;
                },
            }, ct);
            password = null;
            j.In = result.InputBytes;
            j.Out = result.OutputBytes;
            j.Output = result.Path;
            j.Warnings += result.Warnings.Count;
            lock (j.Log) j.Log.AddRange(result.Warnings.Select(w => "warning: " + w));
        }
        finally
        {
            j.Planning = false;
            if (cluster is not null) await cluster.DisposeAsync();
        }
        LeftOutOfScan(j, scan, 0, []);
        if (recycle) MoveOriginals(j, verify, plan, result, ct);
    }

    /// <summary>Records what a compress job left out: the scan's skipped inputs plus <paramref name="more"/>.</summary>
    private static void LeftOutOfScan(Job j, ScanResult scan, int moreCount, IReadOnlyList<string> more)
    {
        var lines = scan.Skipped.Concat(more).Select(DisplayText.Message).ToList();
        foreach (var l in lines) j.Add("left out: " + l);
        j.LeftOut = scan.Skipped.Count + moreCount;
        j.LeftOutDetails = Capped(lines, j.LeftOut);
    }

    /// <summary>At most <see cref="MaxLeftOutLines"/> lines, then "and N more".</summary>
    private static IReadOnlyList<string> Capped(IReadOnlyList<string> lines, int total)
    {
        if (lines.Count <= MaxLeftOutLines && total <= lines.Count) return lines;
        var kept = lines.Take(MaxLeftOutLines).ToList();
        int more = Math.Max(total, lines.Count) - kept.Count;
        if (more > 0) kept.Add($"and {more:N0} more");
        return kept;
    }

    private async Task CompressZipAsync(Job j, OsmiumSettings s, bool recycle, CancellationToken ct)
    {
        var r = j.Request;
        if (r.Profile is not null) j.Add("the profile does not apply to ZIP files");
        j.Phase = "Scanning";
        var scan = Scanner.Scan(r.Inputs, new ScanOptions { Excludes = s.Compression.Excludes, IncludeHidden = s.Compression.IncludeHidden }, ct);
        if (scan.Files.Count == 0 && scan.Dirs.Count == 0) { LeftOutOfScan(j, scan, 0, []); throw new InvalidOperationException(NothingToCompress); }
        j.Phase = "Writing";
        j.Total = scan.Files.Sum(f => f.Size);
        var zip = await ZipCreator.CreateAsync(scan, new ZipOptions
        {
            OutputPath = r.Output,
            Overwrite = r.Overwrite,
            Verify = true,
            Gate = j.Gate,
            Progress = p =>
            {
                var v = ZipStatus(p);
                j.Phase = v.Phase;
                j.Fraction = v.Fraction;
                if (v.Total is { } total) j.Total = total;
                if (v.In is { } read) j.In = read;
                j.Detail = v.Detail;
            },
        }, ct);
        j.In = zip.BytesIn;
        j.Out = zip.BytesOut;
        j.Output = zip.OutputPath;
        lock (j.Log) j.Log.AddRange(zip.Warnings.Select(w => "warning: " + w));
        // The ZIP result already counts the scan's skipped inputs, and its warnings start with them: each is recorded once.
        LeftOutOfScan(j, scan, zip.LeftOut - scan.Skipped.Count, [.. zip.Warnings.Skip(scan.Skipped.Count)]);
        if (recycle) j.Add("kept the originals: the Recycle Bin option applies to .osa archives");
    }

    /// <summary>
    /// Once the archive is complete: moves the inputs that every rule of <see cref="RecycleCandidates"/> allows to the
    /// Recycle Bin, in one operation, and logs for each input "moved to the Recycle Bin: path" or "kept path: reason".
    /// Never throws: the archive is good whatever happens here, so the job completes, with a warning when moving
    /// failed. Whatever could not be checked or moved stays where it is.
    /// </summary>
    private void MoveOriginals(Job j, bool verified, ArchivePlan plan, BuildResult result, CancellationToken ct)
    {
        j.Phase = "Moving the originals to the Recycle Bin";
        var r = j.Request;
        void Log(string line) => j.Add(line);
        RecycleDecision decision;
        Func<string, string?> recheck = _ => "it could not be checked again";
        try
        {
            var facts = new RecycleFacts
            {
                Inputs = r.Inputs, Outcome = ct.IsCancellationRequested ? JobState.Canceled : JobState.Completed,
                VerifiedBlocks = verified, Build = result,
            };
            if (_recycler is null) decision = RecycleDecision.KeepAll(r.Inputs, "Osmium has no Recycle Bin to use on this system");
            else if (RecycleCandidates.JobBlocker(facts) is { } blocker) decision = RecycleDecision.KeepAll(r.Inputs, blocker);
            else
            {
                // A paused job checks and moves nothing until it is resumed.
                j.Gate.WaitIfPaused(ct);
                // The archive as its index is read: from now on it must stay so.
                var checkedAt = File.GetLastWriteTimeUtc(result.Path);
                // In the archive means listed by the archive's own index: the planner leaves files out (rules, unreadable
                // files), so the scan alone does not say what the archive holds. An encrypted archive is read with the
                // key the job derived (its cache); the password itself is gone.
                var (files, dirs) = RecycleCandidates.InArchive(plan.Files.Select(f => f.Src), plan.Dirs, ReadIndex(result.Path, () => null));
                var archived = facts with { ArchivedFiles = files, ArchivedDirs = dirs, ArchiveModifiedUtc = checkedAt };
                j.Gate.WaitIfPaused(ct);
                decision = RecycleCandidates.Decide(archived, _recycler.DriveTypeOf, ct);
                // The same rules once more for each input just before it moves: it may have changed since.
                var lastCheck = RecycleCandidates.Recheck(archived, _recycler.DriveTypeOf, ct);
                recheck = path =>
                {
                    try { j.Gate.WaitIfPaused(ct); }
                    catch (OperationCanceledException) { return RecycleCandidates.Canceled; }
                    return lastCheck(path);
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            decision = RecycleDecision.KeepAll(r.Inputs, RecycleCandidates.Canceled);
        }
        catch (Exception e)
        {
            Log("warning: the originals could not be checked, so none were moved: " + e.Message);
            decision = RecycleDecision.KeepAll(r.Inputs, "it could not be checked");
        }

        var move = decision.Move;
        // The inputs that are to stay and are in place now: afterwards, each must still be there.
        var staying = decision.Keep.Select(k => k.Path).Where(InPlace).ToHashSet(StringComparer.Ordinal);
        var outcomes = new Dictionary<string, RecycleOutcome>(StringComparer.Ordinal);
        int others = 0;
        if (move.Count > 0)
        {
            try
            {
                var handedOver = move.ToHashSet(StringComparer.Ordinal);
                foreach (var o in _recycler!.Recycle(move, recheck, ct))
                {
                    if (handedOver.Contains(o.Path)) outcomes[o.Path] = o;
                    else
                    {
                        others++;
                        Log($"warning: the Recycle Bin operation also affected {o.Path}, which was not to move: {o.Reason}");
                    }
                }
            }
            catch (Exception e) { Log("warning: moving the originals to the Recycle Bin failed: " + e.Message); }
        }

        int moved = 0, kept = 0, gone = 0, failed = 0;
        foreach (var input in decision.Inputs)
        {
            bool inPlace = InPlace(input.Path);
            if (!input.Moves)
            {
                if (inPlace || !staying.Contains(input.Path))
                {
                    kept++;
                    Log($"kept {input.Path}: {input.Reason}");
                }
                else
                {
                    gone++;
                    Log($"warning: {input.Path} was to stay ({input.Reason}), but it is no longer in place");
                }
                continue;
            }
            outcomes.TryGetValue(input.Path, out var o);
            if (o is { Recycled: true } && !inPlace)
            {
                moved++;
                Log("moved to the Recycle Bin: " + input.Path);
            }
            else if (inPlace)
            {
                kept++;
                failed++;
                Log($"kept {input.Path}: {(o is { Recycled: true } ? "it is still in place, although the Recycle Bin reported it as moved" : o?.Reason ?? "the Recycle Bin did not take it")}");
            }
            else
            {
                gone++;
                failed++;
                Log($"warning: {input.Path} is no longer in place, but the Recycle Bin did not confirm that it holds it{(o?.Reason is { } why ? $" ({why})" : "")}");
            }
        }
        if (failed > 0) Log($"warning: {failed} of {move.Count} item{(move.Count == 1 ? "" : "s")} could not be moved to the Recycle Bin");
        j.Recycle = new RecycleSummary(moved, kept, gone, others);
        Log("originals: " + j.Recycle);

        static bool InPlace(string path) => Path.IsPathFullyQualified(path) && (File.Exists(path) || Directory.Exists(path));
    }

    // ------------------------------------------------------------------ extract and test

    /// <summary>The questions and allowances of one extract or test job, kept across the openings of its archive.</summary>
    private sealed class OpenState
    {
        public string? FirstPassword;
        public int WrongPasswords;
        public long? MemoryBudget;
        public bool AllowWeak, AllowLargeExpansion, AllowSlow;
    }

    private const int PasswordAttempts = 3;

    /// <summary>Opens the archive with a password callback used at most once; the first opening uses the request's
    /// password, every later one asks.</summary>
    private IArchiveSource Open(Job j, string archive, OpenState st, ImportLimits limits, CancellationToken ct)
    {
        bool asked = false;
        string? Password()
        {
            if (asked) return null;
            asked = true;
            j.Phase = "Checking the password…";
            string? p = st.FirstPassword ?? PasswordPrompt?.Invoke(archive);
            st.FirstPassword = null; // a wrong one is never tried again
            return p;
        }
        j.Phase = "Opening";
        long read = 0;
        return OpenSource(archive, new ArchiveOpenOptions
        {
            Password = Password,
            Limits = limits with
            {
                MemoryBudgetBytes = st.MemoryBudget ?? limits.MemoryBudgetBytes,
                AllowLargeExpansion = st.AllowLargeExpansion || limits.AllowLargeExpansion,
            },
            AllowWeakProtection = st.AllowWeak,
            AllowSlowKdf = st.AllowSlow,
            KeyCache = _jobKeys,
            KdfProgress = new SyncProgress<double>(f => { j.Phase = "Checking the password…"; j.Detail = $"{f:P0}"; }),
            ListingProgress = new SyncProgress<long>(b => { read = b; j.In = b; j.Detail = $"{TrayTextBytes(b)} read"; }),
        }, ct);
    }

    private static string TrayTextBytes(long b) => Tray.TrayText.Bytes(b);

    /// <summary>
    /// Runs <paramref name="operation"/> on the archive, opening it again after a wrong password (at most three
    /// attempts, each with a fresh source: a failed password stays spent on the old one), after the user allowed more
    /// memory for the key, or weaker protection. The operation runs from the start each time; the password is checked
    /// before anything is written, so a retry never leaves half-done output.
    /// </summary>
    private T WithSource<T>(Job j, string archive, OpenState st, ImportLimits limits, CancellationToken ct, Func<IArchiveSource, T> operation)
    {
        while (true)
        {
            try
            {
                using var source = Open(j, archive, st, limits, ct);
                foreach (var w in source.Warnings) { j.Warnings++; j.Add("warning: " + DisplayText.Message(w)); }
                return operation(source);
            }
            catch (WrongPasswordException)
            {
                st.WrongPasswords++;
                j.Add("wrong password");
                if (st.WrongPasswords >= PasswordAttempts) throw;
                PasswordRejected?.Invoke(archive);
            }
            catch (PasswordRequiredException) { throw new JobStoppedException("No password was given; nothing was written."); }
            // With no one to ask the job fails with the reason; a No from the user stops it (Canceled, with the reason).
            catch (KdfMemoryLimitException e) when (!e.NotEnoughFreeMemory && st.MemoryBudget is null && ConfirmLargeKeyMemory is { } ask)
            {
                if (!ask(archive, e.NeededBytes, e.LimitBytes)) throw new JobStoppedException(e.Message);
                st.MemoryBudget = e.NeededBytes;
                j.Add($"memory for the key raised to {TrayTextBytes(e.NeededBytes)} for this archive");
            }
            catch (KdfCostException e) when (!st.AllowSlow && ConfirmSlowKeyDerivation is { } ask)
            {
                if (!ask(archive, CostQuestion(archive, e))) throw new JobStoppedException(e.Message);
                st.AllowSlow = true;
                j.Add("checking the password although it takes more work than any preset, as asked");
            }
            catch (WeakProtectionException e) when (!st.AllowWeak && ConfirmOpenAnyway is { } ask)
            {
                if (!ask(archive, WeakQuestion(archive, e))) throw new JobStoppedException(e.Message);
                st.AllowWeak = true;
                j.Add("opened although protected weakly, as asked");
            }
            catch (UnprotectedDataException e) when (!st.AllowWeak && ConfirmOpenAnyway is { } ask)
            {
                if (!ask(archive, UnprotectedQuestion(archive, e))) throw new JobStoppedException(e.Message);
                st.AllowWeak = true;
                j.Add("opened although it holds data outside its protected parts, as asked");
            }
        }
    }

    /// <summary>F7's cost question.</summary>
    public static string CostQuestion(string archive, KdfCostException e) =>
        $"Checking the password of {DisplayText.Escape(Path.GetFileName(archive))} takes more work than any Osmium preset asks for ({CostText(e.Parameters)}). "
        + "It can take a long time on this PC, and the archive may have been made by modified software. Check it anyway?";

    /// <summary>F7's memory question.</summary>
    public static string MemoryQuestion(string archive, long needed, long limit) =>
        $"Checking the password of {DisplayText.Escape(Path.GetFileName(archive))} needs {SizeWords(needed)} of memory, more than the {SizeWords(limit)} Osmium may use on this PC "
        + $"(Settings → Performance → Memory limit). Use {SizeWords(needed)} for this archive?";

    /// <summary>"4 GiB", "1.8 GiB", "512 MiB".</summary>
    public static string SizeWords(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString(bytes % (1L << 30) == 0 ? "0" : "0.#", System.Globalization.CultureInfo.InvariantCulture) + " GiB"
        : (bytes >> 20).ToString(System.Globalization.CultureInfo.InvariantCulture) + " MiB";

    /// <summary>F7's question for weak protection.</summary>
    public static string WeakQuestion(string archive, WeakProtectionException e) =>
        $"{DisplayText.Escape(Path.GetFileName(archive))} is protected more weakly than any Osmium preset ({CostText(e.Parameters)}). It may have been made by modified software. Open it anyway?";

    /// <summary>The cost as F7's questions quote it: "PBKDF2, 1,000 iterations" or "Argon2id, 64 MiB, 1 pass".</summary>
    internal static string CostText(KdfParameters p)
    {
        string text = p.Describe().Replace("PBKDF2-SHA512", "PBKDF2", StringComparison.Ordinal);
        int lanes = text.LastIndexOf(", ", StringComparison.Ordinal);
        return p.Algorithm == KdfAlgorithm.Argon2id && lanes > 0 && text.EndsWith("lanes", StringComparison.Ordinal) | text.EndsWith("lane", StringComparison.Ordinal) ? text[..lanes] : text;
    }

    /// <summary>F7's question for data outside the protected parts.</summary>
    public static string UnprotectedQuestion(string archive, UnprotectedDataException e) =>
        $"{DisplayText.Escape(Path.GetFileName(archive))} holds data outside its protected parts. "
        + (e.MayBeDamage ? "It may be damaged, or it may have been changed by other software." : "It may have been made by modified software.")
        + " Open it anyway?";

    /// <summary>The part of a ZIP job's fraction that writing takes; checking the written ZIP takes the rest.</summary>
    internal const double ZipWritingShare = 0.8;

    /// <summary>What a ZIP job shows for one progress report: "Writing" with the source bytes read, then "Verifying"
    /// while the written ZIP is checked, its fraction going on from where writing ended; a null part is left as it is.</summary>
    internal static (string Phase, double Fraction, long? Total, long? In, string Detail) ZipStatus(ZipProgress p)
    {
        double done = p.BytesTotal > 0 ? Math.Clamp((double)p.BytesDone / p.BytesTotal, 0, 1) : 0;
        return p.Phase == ZipPhase.Verifying
            ? ("Verifying", ZipWritingShare + (1 - ZipWritingShare) * done, null, null, $"checking {p.FilesTotal:N0} files")
            : ("Writing", ZipWritingShare * done, p.BytesTotal, p.BytesDone, $"{p.FilesDone}/{p.FilesTotal} files");
    }

    /// <summary>What an extract or test job shows for one progress report; a null part is left as it is.</summary>
    internal static (string Phase, double Fraction, long? Total, long? In, string? Detail) ExtractStatus(ExtractProgress p, bool test)
    {
        // The password is checked before anything is written: a phase of its own, its fraction the bytes checked.
        if (p.CheckingPassword)
            return ("Checking the password", p.CheckTotal > 0 ? Math.Clamp((double)p.CheckDone / p.CheckTotal, 0, 1) : 0, null, null, null);
        string phase = test ? "Testing" : "Extracting";
        return p.BytesTotal > 0
            ? (phase, Math.Clamp((double)p.BytesDone / p.BytesTotal, 0, 1), p.BytesTotal, p.BytesDone, $"{p.FilesDone}/{p.FilesTotal} files")
            // The total is unknown: the fraction stays 0 and BytesIn counts archive bytes read.
            : (phase, 0, 0, p.BytesDone, $"{p.FilesDone} files so far");
    }

    private void Extract(Job j, string? password, CancellationToken ct, bool test)
    {
        var r = j.Request;
        string archive = r.Inputs[0];
        var s = _settings();
        var limits = ImportLimits.Default with { MemoryBudgetBytes = MemoryBudget(s) };
        var st = new OpenState { FirstPassword = password };
        password = null;
        // A queued job that was paused waits here; once it runs, extraction stops at its next checkpoint while paused.
        j.Gate.WaitIfPaused(ct);

        var progress = new SyncProgress<ExtractProgress>(p =>
        {
            var v = ExtractStatus(p, test);
            j.Phase = v.Phase;
            j.Fraction = v.Fraction;
            if (v.Total is { } total) j.Total = total;
            if (v.In is { } read) j.In = read;
            if (v.Detail is { } detail) j.Detail = detail;
        });

        ArchiveExtractResult res;
        long fileLength = 0;
        if (test)
        {
            res = WithSource(j, archive, st, limits, ct, source =>
            {
                fileLength = source.FileLength;
                try { return source.Test(null, progress, ct); }
                catch (ExpansionLimitException e)
                {
                    if (!AskExpansion(archive, source.FileLength, e.OutputBytes)) throw Stopped(e.Factor);
                    st.AllowLargeExpansion = true;
                    j.Add("testing again from the start: the archive may expand beyond the usual limit, as asked");
                    throw new RetryOpen();
                }
            }, retryOnSignal: true);
            j.Output = archive;
        }
        else
        {
            string destination = Path.GetFullPath(r.Output);
            StagingRecord? record = null;
            StagingRecords? records = null;
            string target = destination;
            if (r.SmartFolder)
            {
                Directory.CreateDirectory(destination);
                records = new StagingRecords(StagingFile(), j.Add);
                string staging = Path.Combine(destination, ExtractTarget.NewStagingName());
                record = records.Add(staging, archive, destination, Guid.Empty);
                Directory.CreateDirectory(staging);
                target = staging;
                j.Add("extracting into " + staging);
            }
            j.Writing = target;
            try
            {
                res = WithSource(j, archive, st, limits, ct, source =>
                {
                    fileLength = source.FileLength;
                    return ExtractFrom(j, source, archive, target, limits, st, progress, ct);
                }, retryOnSignal: false);
            }
            finally
            {
                if (record is not null) Finalize(j, records!, record, archive, destination, target);
            }
            j.Output ??= destination;
        }

        j.Out = fileLength;
        j.Unverified = res.Unverified;
        j.Warnings += res.Warnings.Count;
        foreach (var w in res.Warnings) j.Add("warning: " + DisplayText.Message(w));
        foreach (var e in res.Errors) j.Add("error: " + DisplayText.Message(e));
        if (res.Renamed > 0) j.Add($"{res.Renamed} file(s) got a free name beside an existing one");
        j.LeftOut = res.LeftOut;
        j.LeftOutDetails = Capped(res.Errors.Select(DisplayText.Message).ToList(), res.LeftOut);
        if (res.FilesFailed > 0 || res.NeedNewerVersion > 0)
        {
            int newer = res.NeedNewerVersion, damaged = res.FilesFailed;
            bool onlyNewer = damaged == 0 && res.SkippedUnsafe + res.SkippedLinks + res.SkippedUnsupported == 0 && res.Unverified == 0;
            if (newer > 0 && onlyNewer && res.NotChecked == 0)
                throw new InvalidDataException($"{newer} file(s) need a newer version of Osmium; every other file verified.");
            if (newer > 0 && onlyNewer)
                throw new InvalidDataException($"{newer} file(s) need a newer version of Osmium, {res.NotChecked} could not be checked within the memory limit; "
                    + "none was found damaged. Raise the memory limit in Settings and test again.");
            throw new InvalidDataException($"{damaged} file(s) failed verification{(newer > 0 ? $", {newer} need a newer version of Osmium" : "")}"
                + $"{(res.NotChecked > 0 ? $", {res.NotChecked} could not be checked within the memory limit" : "")}; {res.Errors.Count} error(s).");
        }
        if (res.NotChecked > 0)
            throw new InvalidDataException($"{res.NotChecked} file(s) could not be checked within the memory limit; none was found damaged. "
                + "Raise the memory limit in Settings and test again.");
    }

    /// <summary>Thrown inside an operation to open the archive again with the allowances changed.</summary>
    private sealed class RetryOpen : Exception;

    private T WithSource<T>(Job j, string archive, OpenState st, ImportLimits limits, CancellationToken ct, Func<IArchiveSource, T> operation, bool retryOnSignal)
    {
        while (true)
        {
            try { return WithSource(j, archive, st, limits, ct, operation); }
            catch (RetryOpen) when (retryOnSignal) { }
        }
    }

    private bool AskExpansion(string archive, long fileLength, long bytes)
    {
        double factor = fileLength <= 0 ? double.PositiveInfinity : (double)bytes / fileLength;
        return ConfirmLargeExpansion?.Invoke(archive, factor, bytes) == true;
    }

    private static JobStoppedException Stopped(double factor) =>
        new($"Stopped: this archive expands to more than {(double.IsFinite(factor) ? Math.Floor(factor) : 1000):N0} times its size.");

    /// <summary>One extraction of the open archive into <paramref name="target"/>: the free-space and expansion checks
    /// before writing, the replaced files to the Recycle Bin, and the second pass after "Extract anyway".</summary>
    private ArchiveExtractResult ExtractFrom(Job j, IArchiveSource source, string archive, string target, ImportLimits limits, OpenState st,
        IProgress<ExtractProgress> progress, CancellationToken ct)
    {
        var r = j.Request;
        var files = source.ItemsComplete ? source.Items.Where(i => !i.IsDirectory).Select(i => ArchiveSources.CleanPath(i.Path)).ToHashSet(StringComparer.Ordinal) : null;
        Func<ArchiveItem, bool>? firstSelect = null;
        if (r.Include is { Count: > 0 })
        {
            var include = EntrySelection.Build(r.Include, files is null ? null : files.Contains);
            firstSelect = i => include(i.Path);
        }
        string? strip = string.IsNullOrEmpty(r.IncludeBase) ? null : r.IncludeBase;

        // What will be written, when the archive says: checked before anything is.
        long? size = null;
        if (source.ItemsComplete)
        {
            var chosen = source.Items.Where(i => !i.IsDirectory && (firstSelect?.Invoke(i) ?? true) && (strip is null || EntrySelection.MapPath(i.Path, strip) is not null)).ToList();
            size = chosen.All(i => i.Size is not null) ? chosen.Sum(i => i.Size!.Value) : null;
        }
        else if (firstSelect is null && strip is null) size = source.TotalSize;
        if (size is { } total)
        {
            j.Total = total;
            if (VolumeSpace(target) is { } space)
            {
                long reserve = Math.Max(limits.FreeSpaceReserveBytes, (long)(limits.FreeSpaceReserveFraction * space.Total));
                if (total > space.Free - reserve)
                    throw new IOException($"Not enough free space: extracting needs {TrayTextBytes(total)}, and {TrayTextBytes(Math.Max(0, space.Free - reserve))} can be used on this drive (keeping {TrayTextBytes(reserve)} free).");
            }
            if (!st.AllowLargeExpansion && total > limits.ExpansionFloorBytes && total > limits.MaxExpansionRatio * source.FileLength)
            {
                if (!AskExpansion(archive, source.FileLength, total)) throw Stopped((double)total / Math.Max(1, source.FileLength));
                st.AllowLargeExpansion = true;
                j.Add("extracting although the archive expands beyond the usual limit, as asked");
            }
        }

        var mode = r.Overwrite ? OverwriteMode.Overwrite : OverwriteMode.Rename;
        Action<string>? beforeReplace = r.Overwrite ? path => ToRecycleBin(j, path) : null;
        var before = st.AllowLargeExpansion ? null : Existing(target);
        var request = new ArchiveExtractRequest
        {
            Select = firstSelect, StripPrefix = strip, Overwrite = mode, BeforeReplace = beforeReplace, Gate = j.Gate,
            Limits = limits with { AllowLargeExpansion = st.AllowLargeExpansion, MemoryBudgetBytes = st.MemoryBudget ?? limits.MemoryBudgetBytes },
        };
        try
        {
            return source.Extract(target, request, progress, ct);
        }
        catch (ExpansionLimitException e)
        {
            // Sizes were unknown or wrong: some files are already written. They are kept and listed.
            var written = before is null ? [] : Existing(target)?.Except(before, StringComparer.OrdinalIgnoreCase).ToList() ?? [];
            foreach (var w in written) j.Add("already extracted: " + w);
            if (before is null || !AskExpansion(archive, source.FileLength, e.OutputBytes)) throw Stopped(e.Factor);
            j.Add($"continuing: {written.Count} files already extracted are kept");
            st.AllowLargeExpansion = true;
            var writtenSet = written.ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Only what the first pass did not write, in the user's own overwrite mode; a name the first pass took gets
            // a free name as in one pass, and is never replaced or skipped as existing.
            bool WrittenBefore(ArchiveItem i)
            {
                string? rel = strip is null ? i.Path : EntrySelection.MapPath(i.Path, strip);
                return rel is not null && writtenSet.Contains(Path.GetFullPath(Path.Combine([target, .. rel.Split('/')])));
            }
            var second = source.Extract(target, request with
            {
                Select = i => (firstSelect?.Invoke(i) ?? true) && !WrittenBefore(i),
                Limits = request.Limits with { AllowLargeExpansion = true },
                WrittenEarlier = written,
            }, progress, ct);
            return second with
            {
                FilesOk = second.FilesOk + written.Count,
                Written = [.. written.Select(w => new ExtractedFile(-1, w)), .. second.Written],
            };
        }
    }

    /// <summary>The files below <paramref name="folder"/> now (full paths), or null when there are too many to list.</summary>
    private static HashSet<string>? Existing(string folder)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(folder)) return set;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            foreach (var f in Directory.EnumerateFiles(folder, "*", options))
            {
                set.Add(Path.GetFullPath(f));
                if (set.Count > 200_000) return null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return set;
    }

    /// <summary>Before a file is replaced: it goes to the Recycle Bin on a drive that has one; if it cannot, the
    /// replacement fails for that one file and the old file stays. On other drives it is replaced.</summary>
    private void ToRecycleBin(Job j, string path)
    {
        if (_recycler is null || _recycler.DriveTypeOf(path) != DriveType.Fixed) return;
        var outcome = _recycler.Recycle([path], _ => null, CancellationToken.None).FirstOrDefault(o => string.Equals(o.Path, path, StringComparison.OrdinalIgnoreCase));
        if (outcome is not { Recycled: true })
            throw new IOException("the existing file could not be moved to the Recycle Bin, so it was kept" + (outcome?.Reason is { } why ? $" ({why})" : ""));
        j.Add("replaced, the old file is in the Recycle Bin: " + path);
    }

    /// <summary>Extract here's last step, after success, cancel and failure alike: moves what the staging folder holds
    /// to its place and removes the record (an empty folder is removed); if that fails, the record stays for the next
    /// start and the log says where the files are.</summary>
    private static void Finalize(Job j, StagingRecords records, StagingRecord record, string archive, string destination, string staging)
    {
        try
        {
            if (!Directory.Exists(staging)) { records.Remove(record); return; }
            if (!Directory.EnumerateFileSystemEntries(staging).Any())
            {
                Directory.Delete(staging);
                records.Remove(record);
                return;
            }
            var d = ExtractTarget.Finish(staging, destination, archive);
            records.Remove(record);
            j.Output = d.Target;
            j.Writing = d.Target;
            j.Add("extracted to " + d.Target);
            if (d.Renamed)
            {
                j.Warnings++;
                j.Add($"warning: {Path.GetFileName(d.Target)} got a free name: an item of that name was already in {destination}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            j.Warnings++;
            j.Add($"warning: the extracted files could not be moved, so they are in {staging}: {e.Message}");
            j.Output = staging;
        }
    }

    private static (long Free, long Total)? DefaultVolumeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return null;
            var d = new DriveInfo(root);
            return d.IsReady ? (d.AvailableFreeSpace, d.TotalSize) : null;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    // ------------------------------------------------------------------ history

    internal sealed record HistoryEntry(string Name, JobKind Kind, JobState State, long In, long Out, string? Output, DateTime Created, double Seconds, string? Error,
        RecycleSummary? Recycle = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int LeftOut = 0,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int Unverified = 0,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? LeftOutDetails = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int Warnings = 0);

    private void SaveHistory()
    {
        if (_historyFile is null) return;
        try
        {
            List<HistoryEntry> h;
            lock (_lock)
                h = _jobs.Where(j => j.Terminal).TakeLast(50)
                    .Select(j => new HistoryEntry(Snap(j, withLog: false).Name, j.Request.Kind, j.State, j.In, j.Out, j.Output, j.Created, j.Clock.Elapsed.TotalSeconds, j.Error, j.Recycle,
                        j.LeftOut, j.Unverified, j.LeftOutDetails.Count == 0 ? null : j.LeftOutDetails, j.Warnings)).ToList();
            AtomicFile.WriteAllText(_historyFile, JsonSerializer.Serialize(h, DesktopJson.Default.ListHistoryEntry));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private void LoadHistory()
    {
        if (_historyFile is null || !File.Exists(_historyFile)) return;
        List<HistoryEntry?>? entries;
        try { entries = JsonSerializer.Deserialize(File.ReadAllText(_historyFile), DesktopJson.Default.ListHistoryEntry)?.Cast<HistoryEntry?>().ToList(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            HistoryProblem = "The job history could not be read: " + e.Message;
            return;
        }
        foreach (var h in entries ?? [])
        {
            // Only finished jobs of a known kind with a name: a hand-edited or foreign file cannot bring back a live job.
            if (h is null || h.Name is null || !Enum.IsDefined(h.Kind) || h.State is not (JobState.Completed or JobState.Failed or JobState.Canceled)) continue;
            // Kept as written (older entries are local times): the order comes from the sequence, never the clock.
            var j = new Job(new JobRequest { Kind = h.Kind, Name = h.Name, Output = h.Output ?? "" }, ++_seq)
            {
                State = h.State, In = h.In, Out = h.Out, Output = h.Output, Created = h.Created, Error = h.Error, Phase = h.State.ToString(), Fraction = 1,
                Recycle = h.Recycle, LeftOut = Math.Max(0, h.LeftOut), Unverified = Math.Max(0, h.Unverified), Warnings = Math.Max(0, h.Warnings),
                LeftOutDetails = h.LeftOutDetails?.Where(l => l is not null).Take(MaxLeftOutLines + 1).ToList() ?? [],
            };
            lock (_lock) _jobs.Add(j);
        }
    }

    /// <summary>Stops: queued jobs become Canceled (and are recorded), the running one is canceled and waited for, no
    /// new job is accepted, and the history is saved.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var j in _jobs.Where(j => j.State == JobState.Queued))
            {
                j.State = JobState.Canceled;
                j.Phase = "Canceled";
                j.Error = "Osmium exited before this job started.";
                j.Request.Password = null;
            }
        }
        _shutdown.Cancel();
        // Canceled before the gate opens, so a paused job never starts work on its way out.
        lock (_lock) foreach (var j in _jobs.Where(j => !j.Terminal)) { j.Cts.Cancel(); j.Gate.Resume(); }
        try { _loop.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
        SaveHistory();
    }
}
