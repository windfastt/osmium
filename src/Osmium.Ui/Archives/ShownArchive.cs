using Avalonia.Threading;
using Osmium.Core.Archives;
using Osmium.Core.Container;
using Osmium.Desktop.Archives;
using Osmium.Desktop.Link;

namespace Osmium.Ui.Archives;

/// <summary>
/// The archive the page shows, while it shows it: its entries, folders, details and warnings, the open source for
/// operations (one at a time; closed after two minutes without one and opened again, with the password that worked,
/// when the next one starts), the allowances the user gave at open, and the password that worked. A reopen that finds
/// the file or the entries an operation uses changed does nothing (<see cref="RetryStatus.Changed"/>). Disposing it
/// forgets the password and closes the source.
/// </summary>
internal sealed class ShownArchive : IDisposable
{
    /// <summary>How long the source stays open without an operation.</summary>
    internal static TimeSpan IdleClose { get; set; } = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<string>? _codecs;
    private readonly AllowanceFactory _open;
    private readonly Func<string?> _ask;
    private readonly Action _rejected;
    private readonly DispatcherTimer _idle;
    private IArchiveSource? _source;
    private bool _disposed;

    public ShownArchive(IArchiveSource source, string? password, OpenAllowances allowances, AllowanceFactory open, Func<string?> ask, Action rejected)
    {
        _source = source;
        Path = source.Path;
        Kind = source.Kind;
        FormatName = source.FormatName;
        IsEncrypted = source.IsEncrypted;
        FileLength = source.FileLength;
        TotalSize = source.TotalSize;
        ItemsComplete = source.ItemsComplete;
        Items = source.Items;
        Details = source.Details;
        Warnings = source.Warnings;
        Tree = ArchiveTree.Build(Items);
        Password = password;
        Allowances = allowances;
        Stamp = ArchiveStamp.Of(Path);
        _open = open;
        _ask = ask;
        _rejected = rejected;
        if (source is OsaArchiveSource osa)
        {
            BlockLines = osa.Reader.Blocks.Take(10_000).Select(b =>
                $"#{b.Frame,5}  {b.RawSize,14:N0} → {b.PackedSize,14:N0}  {b.Descriptor.Spec}").ToList();
            PlanLog = osa.Reader.Index.Metadata.TryGetValue("plan", out var plan) ? Core.Text.PlanLogText.Lines(plan) : null;
            Creator = osa.Reader.Creator;
            Profile = osa.Reader.Index.MetaString("profile") is { } profile ? Core.Text.DisplayText.Escape(profile, 64) : null;
            NeedsNewerVersion = osa.Reader.Blocks.Any(b => b.Descriptor.NewerVersion is not null);
            Experimental = osa.Reader.Header.Experimental;
            _codecs = osa.Reader.Blocks.Where(b => b.Descriptor.NewerVersion is null)
                .Select(b => b.Descriptor.Spec.Codec.Method.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        _idle = new DispatcherTimer { Interval = IdleClose };
        _idle.Tick += (_, _) => CloseSourceIfIdle();
        _idle.Start();
    }

    public string Path { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    public ArchiveKind Kind { get; }
    public string FormatName { get; }
    public bool IsEncrypted { get; }
    public long FileLength { get; }
    public long? TotalSize { get; }
    public bool ItemsComplete { get; }
    public IReadOnlyList<ArchiveItem> Items { get; }
    public IReadOnlyList<ArchiveDetail> Details { get; }
    public IReadOnlyList<string> Warnings { get; }
    public ArchiveTree Tree { get; }
    public ArchiveStamp Stamp { get; }
    public OpenAllowances Allowances { get; }
    /// <summary>The password that worked (kept while the archive is shown, never logged).</summary>
    public string? Password { get; private set; }
    public IReadOnlyList<string>? BlockLines { get; }
    /// <summary>The stored plan log, escaped and capped to be shown (<see cref="Core.Text.PlanLogText"/>).</summary>
    public IReadOnlyList<string>? PlanLog { get; }
    public string? Creator { get; }
    /// <summary>The .osa profile as stored by the archive, escaped and shortened to be shown.</summary>
    public string? Profile { get; }
    public bool NeedsNewerVersion { get; }
    public bool Experimental { get; }
    /// <summary>Whether the source is open now (tests).</summary>
    internal bool SourceOpen => _source is not null;

    /// <summary>The distinct methods of the files ("zstd, lzma"), at most four.</summary>
    public string Methods()
    {
        if (_codecs is { } codecs)
            return codecs.Count > 4 ? string.Join(", ", codecs.Take(4)) + ", …" : string.Join(", ", codecs);
        var names = new List<string>();
        foreach (var i in Items)
        {
            if (i.Method is not { Length: > 0 } m) continue;
            string codec = m;
            if (!names.Contains(codec, StringComparer.OrdinalIgnoreCase)) names.Add(codec);
            if (names.Count > 4) break;
        }
        return names.Count > 4 ? string.Join(", ", names.Take(4)) + ", …" : string.Join(", ", names);
    }

    /// <summary>
    /// Runs <paramref name="operation"/> on the source on a worker thread, one operation at a time, under the password
    /// retry rule. <paramref name="indices"/> are the entries it uses (checked after a reopen).
    /// </summary>
    public async Task<RetryOutcome<T>> RunAsync<T>(Func<IArchiveSource, CancellationToken, T> operation, IReadOnlyCollection<int> indices, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _idle.Stop();
            return await Task.Run(() =>
            {
                PasswordBox? box = null;
                var source = _source;
                if (source is null)
                {
                    box = PasswordBox.Known(Password, _ask);
                    try { source = Reopen(box.Answer, ct); }
                    catch (WrongPasswordException)
                    {
                        // The cached password no longer opens it: the file changed.
                        return new RetryOutcome<T>(RetryStatus.Changed, default, null, null, 1);
                    }
                    catch (PasswordRequiredException) { return new RetryOutcome<T>(RetryStatus.Cancelled, default, null, null, 1); }
                    if (!Stamp.Same(Path, Items, source, indices))
                    {
                        source.Dispose();
                        return new RetryOutcome<T>(RetryStatus.Changed, default, null, null, 1);
                    }
                }
                var outcome = PasswordRetry.Run(source, s => operation(s, ct), Reopen, _ask, _rejected,
                    s => Stamp.Same(Path, Items, s, indices), box, ct);
                _source = outcome.Source;
                if (outcome.Password is { } worked) Password = worked;
                return outcome;
            }, CancellationToken.None);
        }
        catch
        {
            // Every exception leaves the source usable (rule 5), except a spent password, handled above.
            throw;
        }
        finally
        {
            if (!_disposed) _idle.Start();
            _gate.Release();
        }
    }

    private IArchiveSource Reopen(Func<string?> password, CancellationToken ct) => _open(Allowances, password, ct);

    private void CloseSourceIfIdle()
    {
        if (!_gate.Wait(0)) return;
        try
        {
            _source?.Dispose();
            _source = null;
            _idle.Stop();
        }
        finally { _gate.Release(); }
    }

    /// <summary>Tests: closes the source as the idle timer would.</summary>
    internal void CloseSourceNow() => CloseSourceIfIdle();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idle.Stop();
        Password = null;
        // An operation that runs keeps the source until it ends; the gate makes the close wait for it.
        _ = Task.Run(async () =>
        {
            await _gate.WaitAsync();
            try { _source?.Dispose(); _source = null; }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { AppLog.Warn("Closing an archive: " + e.Message); }
            finally { _gate.Release(); }
        });
    }
}

/// <summary>
/// The window process's temporary session for files opened, dragged and copied from archives. It belongs to the
/// process, never to a page: closing the main window disposes the page but not this. At the process's exit it writes
/// its record and releases its lock, deleting nothing; the tray process cleans it when Osmium exits and at its next
/// start. Started on first use.
/// </summary>
internal static class ArchiveTemp
{
    private static TempSession? _session;
    private static bool _hooked;

    /// <summary>Tests: the root and kept folder to use instead of the user's.</summary>
    internal static (string Root, string Kept)? Override { get; set; }

    /// <summary>The "decrypted into" notice was shown in this process.</summary>
    internal static bool EncryptedNoticeShown { get; set; }

    public static TempSession Session
    {
        get
        {
            if (_session is { } s) return s;
            _session = Override is { } o ? TempSession.Start(o.Root, o.Kept) : TempSession.Start();
            if (!_hooked)
            {
                _hooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Release();
                if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IControlledApplicationLifetime life)
                    life.Exit += (_, _) => Release();
            }
            return _session;
        }
    }

    /// <summary>Whether a session was started in this process.</summary>
    public static bool Started => _session is not null;

    /// <summary>Records and unlocks; deletes nothing.</summary>
    public static void Release() => _session?.Release();

    /// <summary>Tests: forgets the session (after releasing it) so the next use starts a new one.</summary>
    internal static void Reset()
    {
        _session?.Release();
        _session = null;
        EncryptedNoticeShown = false;
    }
}

/// <summary>The archive's facts as the summary line and the Details tiles state them.</summary>
internal sealed record ArchiveFacts(string Files, string FolderCaption, string Original, string ArchiveSize, string? RatioText, double? Bar,
    string Method, string? MethodCaption)
{
    /// <summary>"11 files in 7 folders · 7.2 KB → 1.2 KB (17 %)".</summary>
    public string CountsLine => $"{Files} {FolderCaption} · {Original} → {ArchiveSize}" + (RatioText is { } r ? $" ({r})" : "");

    /// <summary>"Balanced (ppmd)", "Deflate", with the password state for archives whose password is not checked yet.</summary>
    public string MethodLine => Method + (MethodCaption is { Length: > 0 } c ? $" ({c})" : "");

    public static ArchiveFacts Of(ShownArchive s)
    {
        var t = s.Tree;
        string files = Amounts.Files(t.FileTotal);
        string folders = t.FolderTotal == 0 ? "and no folders" : "in " + Amounts.Folders(t.FolderTotal);
        string original = s.TotalSize is { } total ? Amounts.Size(total) : "size unknown";
        string? ratioText = null;
        double? bar = null;
        if (s.TotalSize is { } o && o > 0)
        {
            double ratio = (double)s.FileLength / o;
            ratioText = Math.Round(ratio * 100).ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " %";
            bar = Math.Clamp(ratio, 0, 1);
        }
        string methods = s.Methods();
        string method;
        string? caption;
        if (s.Kind == ArchiveKind.Osa)
        {
            string profile = s.Profile is { Length: > 0 } p ? char.ToUpperInvariant(p[0]) + p[1..] : "";
            method = profile.Length > 0 ? profile : methods.Length > 0 ? methods : "Stored";
            caption = profile.Length > 0 && methods.Length > 0 ? methods : null;
        }
        else
        {
            method = methods.Length > 0 ? methods : "Method unknown";
            caption = null;
        }
        if (s.IsEncrypted && s.Password is null && s.Kind != ArchiveKind.Osa) caption = "Encrypted: password not yet checked";
        return new ArchiveFacts(files, folders, original, Amounts.Size(s.FileLength), ratioText, bar, method, caption);
    }
}
