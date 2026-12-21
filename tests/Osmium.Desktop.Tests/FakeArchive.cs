using Osmium.Core.Archives;
using Osmium.Core.Container;
using Osmium.Desktop.Jobs;

namespace Osmium.Desktop.Tests;

/// <summary>One entry of a <see cref="FakeArchive"/>: its path, its bytes, and the size its header declares (a lying
/// bomb declares less than it writes).</summary>
internal sealed record FakeEntry(string Path, string Text, long? DeclaredSize = null, bool Bomb = false)
{
    public long Size => DeclaredSize ?? Text.Length;
}

/// <summary>
/// The archive behind a fake <see cref="JobManager.OpenSource"/>: entries, an optional password (checked in Open, as
/// an encrypted file list is), and behaviours the tests need. Every open is recorded with its options.
/// </summary>
internal sealed class FakeArchive
{
    public required string Path { get; init; }
    public List<FakeEntry> Entries { get; init; } = [];
    public string? Password { get; init; }
    public long FileLength { get; init; } = 1000;
    /// <summary>Items are not known before extraction (a stream format).</summary>
    public bool Streamed { get; init; }
    /// <summary>Extract and Test ignore cancellation and never return until released.</summary>
    public ManualResetEventSlim? Hang { get; init; }
    /// <summary>Progress with an unknown total; waits on this before finishing (so a snapshot can be taken).</summary>
    public ManualResetEventSlim? HoldUnknownTotal { get; init; }
    public Action? WhileRunning { get; init; }
    public int Unverified { get; init; }
    public int NotChecked { get; init; }
    public int NeedNewerVersion { get; init; }
    /// <summary>What the reader says on opening (an unusual header, a damaged directory read around).</summary>
    public IReadOnlyList<string> ReaderWarnings { get; init; } = [];

    public List<ArchiveOpenOptions> Opens { get; } = [];
    public int PasswordCalls;

    public IArchiveSource Open(string path, ArchiveOpenOptions options, CancellationToken ct)
    {
        Opens.Add(options);
        if (Password is not null)
        {
            Interlocked.Increment(ref PasswordCalls);
            string? p = options.Password?.Invoke();
            if (p is null) throw new PasswordRequiredException();
            if (p != Password) throw new WrongPasswordException();
            // Callbacks are called at most once per source.
            if (options.Password?.Invoke() is not null) throw new InvalidOperationException("password asked twice on one source");
        }
        return new Source(this, options);
    }

    private sealed class Source(FakeArchive a, ArchiveOpenOptions options) : IArchiveSource
    {
        public string Path => a.Path;
        public ArchiveKind Kind => ArchiveKind.Zip;
        public string FormatName => "ZIP";
        public bool IsEncrypted => a.Password is not null;
        public long FileLength => a.FileLength;
        public long? TotalSize => a.Streamed ? null : a.Entries.Sum(e => e.Size);
        public bool ItemsComplete => !a.Streamed;
        public IReadOnlyList<ArchiveItem> Items => a.Streamed ? [] : [.. a.Entries.Select(Item)];
        public IReadOnlyList<ArchiveDetail> Details => [];
        public IReadOnlyList<string> Warnings => a.ReaderWarnings;

        private ArchiveItem Item(FakeEntry e) => new(a.Entries.IndexOf(e), e.Path, false, e.Size, null, null, a.Password is not null, "deflate");

        public ArchiveExtractResult Extract(string destination, ArchiveExtractRequest request, IProgress<ExtractProgress>? progress, CancellationToken ct)
        {
            if (a.Hang is { } hang) { hang.Wait(); return new ArchiveExtractResult(); }
            a.WhileRunning?.Invoke();
            var limits = request.Limits ?? options.Limits;
            var written = new List<ExtractedFile>();
            var taken = new HashSet<string>(request.WrittenEarlier ?? [], StringComparer.OrdinalIgnoreCase);
            int ok = 0, failed = 0, skipped = 0, renamed = 0;
            var errors = new List<string>();
            long output = 0;
            foreach (var e in a.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var item = Item(e);
                if (request.Select is { } select && !select(item)) continue;
                output += e.Text.Length;
                if (e.Bomb && !limits.AllowLargeExpansion) throw new ExpansionLimitException(limits.MaxExpansionRatio, output);
                string target = System.IO.Path.Combine([destination, .. e.Path.Split('/')]);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                bool exists = File.Exists(target) || taken.Contains(target);
                if (exists)
                {
                    if (request.Overwrite == OverwriteMode.Skip && !taken.Contains(target)) { skipped++; continue; }
                    if (request.Overwrite == OverwriteMode.Overwrite && !taken.Contains(target))
                    {
                        try { request.BeforeReplace?.Invoke(target); }
                        catch (IOException x) { failed++; errors.Add($"{e.Path}: {x.Message}"); continue; }
                    }
                    else
                    {
                        string dir = System.IO.Path.GetDirectoryName(target)!, stem = System.IO.Path.GetFileNameWithoutExtension(target), ext = System.IO.Path.GetExtension(target);
                        for (int i = 2; ; i++)
                        {
                            string c = System.IO.Path.Combine(dir, $"{stem} ({i}){ext}");
                            if (!File.Exists(c) && !taken.Contains(c)) { target = c; break; }
                        }
                        renamed++;
                    }
                }
                File.WriteAllText(target, e.Text);
                taken.Add(target);
                written.Add(new ExtractedFile(item.Index, target));
                ok++;
                progress?.Report(new ExtractProgress(output, a.Streamed ? 0 : a.Entries.Sum(x => x.Size), ok, a.Entries.Count, e.Path));
            }
            return new ArchiveExtractResult
            {
                FilesOk = ok, FilesFailed = failed, SkippedExisting = skipped, Renamed = renamed, Errors = errors, Written = written,
                Unverified = a.Unverified,
            };
        }

        public ArchiveExtractResult Test(Func<ArchiveItem, bool>? select, IProgress<ExtractProgress>? progress, CancellationToken ct)
        {
            if (a.Hang is { } hang) { hang.Wait(); return new ArchiveExtractResult(); }
            if (a.HoldUnknownTotal is { } hold)
            {
                progress?.Report(new ExtractProgress(4096, 0, 1, 0, null));
                hold.Wait(ct);
            }
            long output = a.Entries.Sum(e => (long)e.Text.Length);
            if (a.Entries.Any(e => e.Bomb) && !options.Limits.AllowLargeExpansion) throw new ExpansionLimitException(options.Limits.MaxExpansionRatio, output);
            return new ArchiveExtractResult
            {
                FilesOk = a.Entries.Count - a.NotChecked - a.NeedNewerVersion, Unverified = a.Unverified, NotChecked = a.NotChecked,
                NeedNewerVersion = a.NeedNewerVersion,
                Warnings = a.NotChecked > 0 ? ["big.bin: not verified: it could not be checked within the memory limit"] : [],
            };
        }

        public void Dispose() { }
    }
}

/// <summary>A Recycle Bin that records what it was asked to take, and refuses when told to.</summary>
internal sealed class FakeBin : IRecycler
{
    public List<string> Taken { get; } = [];
    public bool Refuse { get; set; }
    public string Folder { get; init; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "osm-fake-bin-" + Guid.NewGuid().ToString("N"));

    public DriveType DriveTypeOf(string path) => DriveType.Fixed;

    public IReadOnlyList<RecycleOutcome> Recycle(IReadOnlyList<string> paths, Func<string, string?> recheck, CancellationToken ct)
    {
        var outcomes = new List<RecycleOutcome>();
        foreach (var p in paths)
        {
            if (Refuse) { outcomes.Add(new RecycleOutcome(p, false, "the Recycle Bin refused it")); continue; }
            Directory.CreateDirectory(Folder);
            File.Move(p, System.IO.Path.Combine(Folder, Guid.NewGuid().ToString("N")));
            Taken.Add(p);
            outcomes.Add(new RecycleOutcome(p, true));
        }
        return outcomes;
    }
}
