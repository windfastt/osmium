using System.Globalization;
using Osmium.Core.Container;

namespace Osmium.Core.Archives.Foreign;

/// <summary>One Extract or Test of a foreign archive: the limits, the selection, where entries go, progress.</summary>
internal sealed class Operation(LimitGuard guard, Func<ForeignEntry, string?> selected, ProgressReporter progress, CancellationToken ct)
{
    public LimitGuard Guard => guard;
    public ProgressReporter Progress => progress;
    public CancellationToken Token => ct;
    public IEntrySink Sink { get; set; } = null!;
    /// <summary>Archive bytes read so far (progress when the total is unknown).</summary>
    public long ArchiveBytesRead { get; private set; }
    public void Read(long bytes) => ArchiveBytesRead += bytes;
    /// <summary>The entry's path below the destination when it is selected (inside the prefix); null otherwise.</summary>
    public string? Selected(ForeignEntry e) => selected(e);
    /// <summary>Extracting with Skip: the file and hard-link entries (by index) whose names are already in the
    /// destination before the start, which the extraction leaves alone; a format need not decode them unless they lie before a file it does write.</summary>
    public IReadOnlySet<int> SkippedAtStart { get; init; } = new HashSet<int>();
    /// <summary>Selected entries (by index) the sink refuses whatever their data (an unsafe name, a device, a method
    /// Osmium cannot read): a format hands them on without content, and need not decode them.</summary>
    public IReadOnlySet<int> RefusedAtStart { get; init; } = new HashSet<int>();
    /// <summary>Whether the run hands the entry to the sink to be written or tested (and so decodes what it needs):
    /// selected, not refused, and not a file left alone as already there.</summary>
    public bool Wanted(ForeignEntry e) => IsWanted(Selected(e), e.Index, SkippedAtStart, RefusedAtStart);
    /// <summary>The one rule for <see cref="Wanted"/>, also used before the operation exists.</summary>
    public static bool IsWanted(string? selected, int index, IReadOnlySet<int> skippedAtStart, IReadOnlySet<int> refusedAtStart) =>
        selected is not null && !skippedAtStart.Contains(index) && !refusedAtStart.Contains(index);
}

/// <summary>
/// What every foreign source shares: the items, the password (asked at most once, lazily, and spent when wrong or
/// refused), the selection and prefix, the limits checked before anything is read, and the guarded writer or tester
/// that receives each selected entry. A format only lists and decodes, in <see cref="Run"/>.
/// </summary>
internal abstract class ForeignSource : IArchiveSource
{
    private readonly Func<string?>? _passwordCallback;
    private bool _passwordAsked;
    private string? _password;
    private Exception? _passwordFailure;
    private List<ArchiveItem> _items = [];
    private IReadOnlyList<ArchiveDetail>? _details;

    private static readonly AsyncLocal<Action<long, long>?> CountedSeam = new();
    /// <summary>For tests (this async flow only): called when an operation ends with what the check before the start
    /// counted (the declared sizes and <see cref="DecodedBeyond"/>) and every byte the limits counted while it ran.</summary>
    internal static Action<long, long>? CountedOverride { get => CountedSeam.Value; set => CountedSeam.Value = value; }

    protected ForeignSource(string path, ArchiveOpenOptions options)
    {
        Path = System.IO.Path.GetFullPath(path);
        Options = options;
        _passwordCallback = options.Password;
        Zone = Extractor.ReadZone(Path);
    }

    /// <summary>Opens the archive for reading (Explorer can still rename or delete it) and takes its length from the
    /// open handle, so that a file put in its place meanwhile is never measured instead.</summary>
    protected Microsoft.Win32.SafeHandles.SafeFileHandle OpenArchive()
    {
        var handle = File.OpenHandle(Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            ArchiveSources.OpenedOverride?.Invoke(Path);
            FileLength = RandomAccess.GetLength(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        return handle;
    }

    /// <summary>The archive's Mark-of-the-Web, read when it was opened.</summary>
    internal ZoneMark Zone { get; }

    protected ArchiveOpenOptions Options { get; }
    protected List<ForeignEntry> Entries { get; private set; } = [];
    protected List<string> OpenWarnings { get; } = [];
    /// <summary>The password was shown right (encrypted headers, or a check that passed): later checks are skipped.</summary>
    protected bool PasswordProven { get; set; }
    /// <summary>The password, once asked (null before).</summary>
    protected string? CurrentPassword => _password;

    public string Path { get; }
    public abstract ArchiveKind Kind { get; }
    public abstract string FormatName { get; }
    public virtual bool IsEncrypted => Entries.Any(e => e.Encrypted);
    public long FileLength { get; private set; }
    public bool ItemsComplete { get; protected set; } = true;
    public IReadOnlyList<ArchiveItem> Items => _items;
    public IReadOnlyList<ArchiveDetail> Details => _details ??= Describe();
    public IReadOnlyList<string> Warnings => OpenWarnings;

    public long? TotalSize
    {
        get
        {
            if (!ItemsComplete) return null;
            long sum = 0;
            foreach (var e in Entries)
            {
                if (!e.HasData) continue;
                if (e.Size is not { } s) return null;
                sum = LimitGuard.Add(sum, s);
            }
            return sum;
        }
    }

    /// <summary>Sets the listing (checked against <see cref="ImportLimits.MaxEntries"/>).</summary>
    protected void SetEntries(List<ForeignEntry> entries, bool complete)
    {
        LimitGuard.CheckEntryCount(entries.Count, Options.Limits);
        Entries = entries;
        _items = entries.ConvertAll(e => e.ToItem());
        ItemsComplete = complete;
        _details = null;
    }

    protected abstract IReadOnlyList<ArchiveDetail> Describe();

    /// <summary>Goes through the archive in its order and hands every entry <see cref="Operation.Selected"/> accepts
    /// to <see cref="Operation.Sink"/>; entries not selected are skipped, and their decoded bytes still counted.</summary>
    protected abstract void Run(Operation op);

    /// <summary>Whether <paramref name="skipped"/>, an entry the run does not hand on (a file already there in Skip
    /// mode, or one refused), is decoded all the same to reach one it does (<paramref name="written"/>, by index).
    /// True unless the format can pass it by without decoding it.</summary>
    protected virtual bool ReadThrough(ForeignEntry skipped, IReadOnlySet<int> written) => true;

    /// <summary>Whether the run decodes the data of <paramref name="e"/>, an entry it hands on or reads through, so
    /// that its password is needed. True unless the format hands such an entry on without reading its data.</summary>
    protected virtual bool DecodesData(ForeignEntry e) => true;

    /// <summary>What the operation decodes beyond the sizes of the selected files it writes or tests, as the listing
    /// tells it: the files of a solid block before the last selected one, the stored targets of links. Counted in the
    /// expansion check before anything is decoded.</summary>
    /// <param name="selected">Each chosen entry's path below the destination (see <see cref="Operation.Selected"/>).</param>
    /// <param name="counted">The indices of the entries whose sizes are already counted.</param>
    /// <param name="notWritten">Selected entries (by index) the run does not write: refused, or left alone as already there.</param>
    /// <param name="writes">The operation extracts (false: it tests, and writes no copies).</param>
    protected virtual long DecodedBeyond(List<ForeignEntry> chosen, Func<ForeignEntry, string?> selected, ISet<int> counted,
        IReadOnlySet<int> notWritten, bool writes) => 0;

    /// <summary>Checks the password on the selected encrypted files (normally the first one), streaming into a
    /// discarding sink under the operation's limits; throws <see cref="WrongPasswordException"/> when it is wrong.
    /// Returns false when nothing in the selection can show whether it is right (7z data without any stored CRC).</summary>
    protected virtual bool VerifyPassword(IReadOnlyList<ForeignEntry> encrypted, string password, Operation op) => true;

    /// <summary>Asks for the password (at most once per source); a refusal stays spent.</summary>
    protected string ObtainPassword()
    {
        if (_passwordFailure is not null)
            throw _passwordFailure is WrongPasswordException ? new WrongPasswordException() : new PasswordRequiredException();
        if (_password is not null) return _password;
        if (!_passwordAsked)
        {
            _passwordAsked = true;
            _password = _passwordCallback?.Invoke();
        }
        if (_password is null)
        {
            _passwordFailure = new PasswordRequiredException();
            throw new PasswordRequiredException();
        }
        return _password;
    }

    /// <summary>Marks the password as wrong for the life of the source.</summary>
    protected WrongPasswordException SpendPassword()
    {
        _password = null;
        _passwordFailure = new WrongPasswordException();
        return new WrongPasswordException();
    }

    public ArchiveExtractResult Extract(string destination, ArchiveExtractRequest request, IProgress<ExtractProgress>? progress, CancellationToken ct)
    {
        var limits = request.Limits ?? Options.Limits;
        return Execute(limits, request.Indices, request.Select, request.StripPrefix, progress, ct, destination, request, request.Gate,
            (op, reserved) => new GuardedExtractor(destination, request, limits, op.Guard, op.Progress, Path, Zone, reserved, op.SkippedAtStart, ct));
    }

    public ArchiveExtractResult Test(Func<ArchiveItem, bool>? select, IProgress<ExtractProgress>? progress, CancellationToken ct) =>
        Execute(Options.Limits, null, select, null, progress, ct, null, null, null, (op, _) => new EntryTester(op.Progress));

    private ArchiveExtractResult Execute(ImportLimits limits, IReadOnlySet<int>? indices, Func<ArchiveItem, bool>? select,
        string? stripPrefix, IProgress<ExtractProgress>? progress, CancellationToken ct, string? destination, ArchiveExtractRequest? request,
        Osmium.Core.Pipeline.PauseGate? gate, Func<Operation, IEnumerable<string>?, IEntrySink> makeSink)
    {
        ct.ThrowIfCancellationRequested();
        var guard = new LimitGuard(limits, FileLength, ct, gate);
        // Checked for empty parts, then compared as cleaned paths on both sides: TAR names often start with "./".
        string? prefix = StripPrefixRule.Normalize(stripPrefix) is { } valid ? ArchiveSources.CleanPath(valid) : null;
        if (string.IsNullOrEmpty(prefix)) prefix = null;
        string? Selected(ForeignEntry e)
        {
            bool chosen = indices is not null ? indices.Contains(e.Index)
                : select is null || select(ItemsComplete && e.Index < _items.Count ? _items[e.Index] : e.ToItem());
            if (!chosen) return null;
            if (prefix is null) return e.Path;
            string path = ArchiveSources.CleanPath(e.Path);
            return path.Length > prefix.Length + 1 && path[prefix.Length] == '/' && path.StartsWith(prefix, StringComparison.Ordinal)
                ? path[(prefix.Length + 1)..] : null;
        }

        // What the listing tells before anything is decoded: the declared output, and which file needs the password.
        // Entries the run does not hand on (refused ones, and when extracting with Skip, files already there) are left
        // out of it when the format need not decode them (each ZIP entry stands alone, a 7z block that holds no entry
        // handed on is not read); one decoded all the same to reach later ones (a TAR stream, a solid 7z block) still
        // counts for the expansion rule and the password, though not for the space needed.
        List<ForeignEntry>? chosen = ItemsComplete ? Entries.Where(e => Selected(e) is not null).ToList() : null;
        var reserved = chosen?.Where(e => e.Type is EntryType.File or EntryType.Directory or EntryType.HardLink).Select(e => Selected(e)!).ToList();
        var skipped = chosen is not null && destination is not null && request is not null
            ? GuardedExtractor.SkippedAtStart(destination, request, limits, Path, reserved, chosen.Select(e => (e, Selected(e)!)))
            : [];
        long declared = 0, output = 0;
        int files = 0, folders = 0;
        bool sizesKnown = chosen is not null;
        var toWrite = new List<long>();
        // Refused whatever their data, as the sink refuses them: an unsafe name, a device, a method Osmium cannot read;
        // when extracting, also a name the extraction's rules refuse (a test writes nothing and checks those).
        var refused = (chosen ?? []).Where(e => e.Unsafe is not null || e.Unsupported is not null || e.Type == EntryType.Special
            || destination is not null && !Target(e)).Select(e => e.Index).ToHashSet();
        var undecoded = new HashSet<ForeignEntry>(); // not handed on, and never decoded
        var counted = new HashSet<int>();
        // Every entry the run hands on, as Run decides it, whatever its type (a 7z link's target is data in its block).
        var written = (chosen ?? []).Where(e => Operation.IsWanted(Selected(e), e.Index, skipped, refused)).Select(e => e.Index).ToHashSet();
        foreach (var e in chosen ?? [])
        {
            bool wanted = written.Contains(e.Index);
            // Not handed on: out of every check, unless the format decodes it all the same to reach one that is.
            if (!wanted && !ReadThrough(e, written)) { undecoded.Add(e); continue; }
            if (wanted && e.Type == EntryType.Directory) folders++;
            if (!e.HasData) continue;
            if (wanted) files++;
            if (e.Size is { } s)
            {
                declared = LimitGuard.Add(declared, s);
                counted.Add(e.Index);
                if (!wanted) continue;
                output = LimitGuard.Add(output, s);
                toWrite.Add(s);
            }
            else if (wanted) sizesKnown = false;
        }

        // Whether the extraction's name rules take the entry (they refuse it otherwise).
        bool Target(ForeignEntry e)
        {
            if (EntryNames.Normalize(Selected(e)!, limits.MaxPathDepth, out var n) is not null) return false;
            EntryNames.MapForWindows(n!, out var mapped);
            return PathSafety.Validate(mapped) is null;
        }
        long beyond = chosen is null ? 0 : DecodedBeyond([.. chosen.Where(e => !undecoded.Contains(e))], Selected, counted,
            skipped.Concat(refused).ToHashSet(), writes: destination is not null);
        guard.CheckDeclared(LimitGuard.Add(declared, beyond));
        Operation? op = null;
        var reporter = new ProgressReporter(progress, sizesKnown ? output : 0, sizesKnown ? files : 0, () => op?.ArchiveBytesRead ?? 0, sizesKnown);
        op = new Operation(guard, Selected, reporter, ct) { SkippedAtStart = skipped, RefusedAtStart = refused };

        // Rule 1: the password is asked lazily and checked before anything is created.
        // Every entry whose encrypted data is decoded, links included (a 7z link's target is in its block).
        var encrypted = chosen?.Where(e => e.Encrypted && !undecoded.Contains(e) && DecodesData(e)).ToList() ?? [];
        if (encrypted.Count > 0)
        {
            string password = ObtainPassword();
            if (!PasswordProven)
            {
                reporter.PasswordCheck(true);
                try { PasswordProven = VerifyPassword(encrypted, password, op); }
                catch (WrongPasswordException) { throw SpendPassword(); }
                reporter.PasswordCheck(false);
            }
        }
        if (destination is not null) FreeSpace.CheckBefore(destination, FreeSpace.Allocation(toWrite, folders), limits);

        var sink = makeSink(op, reserved);
        op.Sink = sink;
        try
        {
            Run(op);
        }
        catch
        {
            (sink as GuardedExtractor)?.Abort();
            throw;
        }
        var result = sink.Result();
        CountedOverride?.Invoke(LimitGuard.Add(declared, beyond), guard.Output);
        reporter.Final();
        return result;
    }

    public virtual void Dispose() { }

    protected static string Count(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
    protected static string Bytes(long b) => FreeSpace.Bytes(b);
}
