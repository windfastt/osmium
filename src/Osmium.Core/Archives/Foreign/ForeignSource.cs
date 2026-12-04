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

    /// <summary>What the operation decodes beyond the sizes of the selected files it writes or tests, as the listing
    /// tells it: the files of a solid block before the last selected one, the stored targets of links. Counted in the
    /// expansion check before anything is decoded.</summary>
    /// <param name="counted">The indices of the entries whose sizes are already counted.</param>
    protected virtual long DecodedBeyond(List<ForeignEntry> chosen, ISet<int> counted) => 0;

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
        return Execute(limits, request.Indices, request.Select, request.StripPrefix, progress, ct, destination, request.Overwrite, request.WrittenEarlier,
            request.Gate, (op, reserved) => new GuardedExtractor(destination, request, limits, op.Guard, op.Progress, Path, Zone, reserved, ct));
    }

    public ArchiveExtractResult Test(Func<ArchiveItem, bool>? select, IProgress<ExtractProgress>? progress, CancellationToken ct) =>
        Execute(Options.Limits, null, select, null, progress, ct, null, OverwriteMode.Rename, null, null, (op, _) => new EntryTester(op.Progress));

    private ArchiveExtractResult Execute(ImportLimits limits, IReadOnlySet<int>? indices, Func<ArchiveItem, bool>? select,
        string? stripPrefix, IProgress<ExtractProgress>? progress, CancellationToken ct, string? destination, OverwriteMode overwrite,
        IReadOnlyCollection<string>? writtenEarlier, Osmium.Core.Pipeline.PauseGate? gate, Func<Operation, IEnumerable<string>?, IEntrySink> makeSink)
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
        // Entries whose names will be refused are left out of it, and when extracting with Skip, files already there:
        // out of the declared output, the password check and the space needed.
        List<ForeignEntry>? chosen = ItemsComplete ? Entries.Where(e => Selected(e) is not null).ToList() : null;
        long declared = 0;
        int files = 0, folders = 0;
        bool sizesKnown = chosen is not null;
        var toWrite = new List<long>();
        var notWritten = new HashSet<ForeignEntry>(); // refused, or skipped as already there
        var counted = new HashSet<int>();
        HashSet<string>? earlier = null;
        string? archiveIdentity = null;
        foreach (var e in chosen ?? [])
        {
            if (e.Unsafe is not null || e.Unsupported is not null || Target(e) is not { } target) { notWritten.Add(e); continue; }
            if (e.Type == EntryType.Directory) folders++;
            if (!e.HasData) continue;
            if (Skipped(target)) { notWritten.Add(e); continue; }
            files++;
            if (e.Size is { } s)
            {
                declared = LimitGuard.Add(declared, s);
                counted.Add(e.Index);
                toWrite.Add(s);
            }
            else sizesKnown = false;
        }

        // With Skip, a file already there is skipped, unless it is the archive being read or a file of an earlier pass:
        // an entry of that name is written under a free name.
        bool Skipped(string target)
        {
            if (destination is null || overwrite != OverwriteMode.Skip || !File.Exists(target)) return false;
            earlier ??= new HashSet<string>((writtenEarlier ?? []).Select(System.IO.Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
            if (earlier.Contains(target)) return false;
            if (string.Equals(target, System.IO.Path.GetFullPath(Path), StringComparison.OrdinalIgnoreCase)) return false;
            archiveIdentity ??= TargetNames.FileIdentity(Path) ?? "";
            return archiveIdentity.Length == 0 || TargetNames.FileIdentity(target) != archiveIdentity;
        }

        // Where the entry goes below the destination by the extraction's name rules; null when they refuse it.
        string? Target(ForeignEntry e)
        {
            if (EntryNames.Normalize(Selected(e)!, limits.MaxPathDepth, out var n) is not null) return null;
            EntryNames.MapForWindows(n!, out var mapped);
            if (PathSafety.Validate(mapped) is not null) return null;
            return destination is null ? mapped : System.IO.Path.Combine(System.IO.Path.GetFullPath(destination), mapped.Replace('/', System.IO.Path.DirectorySeparatorChar));
        }
        guard.CheckDeclared(chosen is null ? declared : LimitGuard.Add(declared, DecodedBeyond(chosen, counted)));
        Operation? op = null;
        var reporter = new ProgressReporter(progress, sizesKnown ? declared : 0, sizesKnown ? files : 0, () => op?.ArchiveBytesRead ?? 0, sizesKnown);
        op = new Operation(guard, Selected, reporter, ct);

        // Rule 1: the password is asked lazily and checked before anything is created.
        var encrypted = chosen?.Where(e => e.Encrypted && e.HasData && !notWritten.Contains(e)).ToList() ?? [];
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

        var reserved = chosen?.Where(e => e.Type is EntryType.File or EntryType.Directory or EntryType.HardLink).Select(e => Selected(e)!);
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
        reporter.Final();
        return result;
    }

    public virtual void Dispose() { }

    protected static string Count(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
    protected static string Bytes(long b) => FreeSpace.Bytes(b);
}
