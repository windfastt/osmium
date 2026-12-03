using System.Globalization;
using Osmium.Core.Archives;
using Osmium.Core.Container;
using Osmium.Core.Crypto;
using Osmium.Core.Pipeline;

namespace Osmium.Desktop.Archives;

/// <summary>What one open may do beyond the defaults, each after the user agreed to that one thing.</summary>
public sealed record OpenAllowances
{
    /// <summary>The memory the key derivation may use (null: the default limit).</summary>
    public long? KdfMemoryLimit { get; init; }
    /// <summary>Protection weaker than any preset, or data outside the protected parts.</summary>
    public bool AllowWeakProtection { get; init; }
    /// <summary>A key derivation that takes more work than the strongest preset.</summary>
    public bool AllowSlowKdf { get; init; }
    /// <summary>An archive that expands to more than the limit while it is listed.</summary>
    public bool AllowLargeExpansion { get; init; }

    public static OpenAllowances None { get; } = new();
}

/// <summary>Opens the archive with these allowances, this password callback and this listing progress.</summary>
public delegate IArchiveSource AllowanceFactory(OpenAllowances allowances, Func<string?> password, CancellationToken ct);

/// <summary>A question the flow asks: title, text, the two button words; true only for <see cref="Yes"/> (No is the
/// default).</summary>
public sealed record OpenQuestion(string Title, string Text, string Yes, string No);

/// <summary>How a banner looks.</summary>
public enum BannerTone { Info, Warning, Error }

/// <summary>What the page shows after an open that did not succeed.</summary>
/// <param name="OfferRecover">Show "Recover files…" (an .osa that could not be read).</param>
public sealed record OpenBanner(BannerTone Tone, string Text, bool OfferRecover = false);

/// <summary>How an open ended: the source (on success), the password that worked, or the banner, or nothing at all
/// (cancelled: the page stays as it was).</summary>
public sealed record OpenOutcome(IArchiveSource? Source, string? Password, OpenBanner? Banner, bool Cancelled)
{
    public bool Opened => Source is not null;
}

/// <summary>
/// The order of an open, as the Archives page drives it (on a worker thread): open with listing progress and cancel; the
/// password (in Open for an encrypted .osa file list or 7z headers, otherwise later); the key-derivation questions
/// (memory, cost), the protection questions (weak protection, unprotected data), each default Cancel, each yes
/// reopening with that one allowance and never another; the expansion question for formats that decompress to list;
/// wrong passwords through the same three-attempt rule as <see cref="PasswordRetry"/>; then the source, or the banner.
/// The question texts are the ones the app shows, word for word.
/// </summary>
public sealed class ArchiveOpenFlow
{
    private readonly string _path;
    private readonly AllowanceFactory _open;
    private readonly Func<OpenQuestion, bool> _ask;
    private readonly Func<string?> _password;
    private readonly Action _rejected;
    private readonly long _defaultMemoryLimit;

    /// <param name="path">The archive.</param>
    /// <param name="open">Opens it with the given allowances and password callback.</param>
    /// <param name="ask">Asks a question (from the worker; the page marshals to the UI thread). True only for yes.</param>
    /// <param name="password">Asks for the password (the host's prompt).</param>
    /// <param name="rejected">A password was wrong (the host forgets it and the next prompt says so).</param>
    /// <param name="defaultMemoryLimit">The memory limit the key derivation has without the memory question.</param>
    public ArchiveOpenFlow(string path, AllowanceFactory open, Func<OpenQuestion, bool> ask, Func<string?> password, Action rejected,
        long defaultMemoryLimit)
    {
        _path = path;
        _open = open;
        _ask = ask;
        _password = password;
        _rejected = rejected;
        _defaultMemoryLimit = defaultMemoryLimit;
    }

    /// <summary>The questions asked so far, in order (tests).</summary>
    public List<OpenQuestion> Asked { get; } = [];

    /// <summary>Every allowance set the open was tried with, in order (tests).</summary>
    public List<OpenAllowances> Tries { get; } = [];

    private string Name => Path.GetFileName(_path);

    private bool IsOsa
    {
        get
        {
            if (_path.EndsWith(".osa", StringComparison.OrdinalIgnoreCase)) return true;
            try { return ArchiveSources.Detect(_path) == ArchiveKind.Osa; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
        }
    }

    private bool Unrecognised
    {
        get
        {
            if (!_path.EndsWith(".osa", StringComparison.OrdinalIgnoreCase)) return false;
            try { return ArchiveSources.Detect(_path) is null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
        }
    }

    public OpenOutcome Run(CancellationToken ct)
    {
        var allow = OpenAllowances.None;
        int wrong = 0;
        while (true)
        {
            var box = new PasswordBox(_password);
            Tries.Add(allow);
            try
            {
                ct.ThrowIfCancellationRequested();
                var source = _open(allow, box.Answer, ct);
                return new OpenOutcome(source, box.Given, null, false);
            }
            catch (OperationCanceledException) { return Cancelled; }
            catch (PasswordRequiredException) { return Cancelled; }
            catch (WrongPasswordException)
            {
                _rejected();
                if (++wrong >= PasswordRetry.MaxAttempts) return Error("Wrong password. The archive was not opened.");
            }
            catch (ArgumentException) when (box.Given is not null)
            {
                // A password that is not valid text (unpaired surrogates) cannot be right.
                _rejected();
                if (++wrong >= PasswordRetry.MaxAttempts) return Error("Wrong password. The archive was not opened.");
            }
            catch (KdfMemoryLimitException e)
            {
                if (e.NotEnoughFreeMemory)
                    return Error($"There is not enough free memory to check the password of {Name} (it needs {GiB(e.NeededBytes)}). Close other programs and try again.");
                if (allow.KdfMemoryLimit is not null) return Error(Escape(e.Message));
                string need = GiB(e.NeededBytes), limit = GiB(e.LimitBytes > 0 ? e.LimitBytes : _defaultMemoryLimit);
                if (!Ask(new OpenQuestion("More memory needed",
                        $"Checking the password of {Name} needs {need} of memory, more than the {limit} Osmium may use on this PC (Settings → Performance → Memory limit). Use {need} for this archive?",
                        $"Use {need}", "Cancel"))) return Cancelled;
                allow = allow with { KdfMemoryLimit = e.NeededBytes };
            }
            catch (KdfCostException e)
            {
                if (allow.AllowSlowKdf) return Error(Escape(e.Message));
                if (!Ask(new OpenQuestion("Slow password check",
                        $"Checking the password of {Name} takes more work than any Osmium preset asks for ({CostText(e.Parameters)}). It can take a long time on this PC, and the archive may have been made by modified software. Check it anyway?",
                        "Check anyway", "Cancel"))) return Cancelled;
                allow = allow with { AllowSlowKdf = true };
            }
            catch (WeakProtectionException e)
            {
                if (allow.AllowWeakProtection) return Error(Escape(e.Message));
                if (!Ask(new OpenQuestion("Weak protection",
                        $"{Name} is protected more weakly than any Osmium preset ({CostText(e.Parameters)}). It may have been made by modified software. Open it anyway?",
                        "Open anyway", "Cancel"))) return Cancelled;
                allow = allow with { AllowWeakProtection = true };
            }
            catch (UnprotectedDataException e)
            {
                if (allow.AllowWeakProtection) return Error(Escape(e.Message));
                string second = e.MayBeDamage ? "It may be damaged, or it may have been changed by other software." : "It may have been made by modified software.";
                if (!Ask(new OpenQuestion("Unprotected data", $"{Name} holds data outside its protected parts. {second} Open it anyway?",
                        "Open anyway", "Cancel"))) return Cancelled;
                allow = allow with { AllowWeakProtection = true };
            }
            catch (ModifiedArchiveException e)
            {
                return Error(Escape(e.Message)); // fake encryption: never a question, never an override
            }
            catch (ExpansionLimitException e)
            {
                if (allow.AllowLargeExpansion) return Error(Escape(e.Message));
                if (!Ask(ExpansionQuestion(Name, e, "Keep reading it?", "Keep reading"))) return Cancelled;
                allow = allow with { AllowLargeExpansion = true };
            }
            catch (NotSupportedException e)
            {
                // A file named .osa that no format recognises may be one whose magic and footer are both damaged.
                return new OpenOutcome(null, null, new OpenBanner(BannerTone.Error, Escape(e.Message), OfferRecover: Unrecognised), false);
            }
            catch (Exception e) when (e is CorruptDataException or IOException or InvalidDataException or UnauthorizedAccessException
                or EntryLimitException or FreeSpaceException)
            {
                return new OpenOutcome(null, null, new OpenBanner(BannerTone.Error, Escape(e.Message), OfferRecover: IsOsa && e is not UnauthorizedAccessException), false);
            }
        }
    }

    private bool Ask(OpenQuestion q)
    {
        Asked.Add(q);
        return _ask(q);
    }

    private static OpenOutcome Cancelled => new(null, null, null, true);

    private static OpenOutcome Error(string text) => new(null, null, new OpenBanner(BannerTone.Error, text), false);

    private static string Escape(string s) => Core.Text.DisplayText.Message(s);

    /// <summary>
    /// The expansion question (S2.3): "photos.tar.gz expands to more than 1,000 times its size (1.2 GB so far). Archives
    /// like this are sometimes made to fill the disk. Keep reading it?" with the caller's last sentence and yes word; the
    /// default is "Stop".
    /// </summary>
    public static OpenQuestion ExpansionQuestion(string archiveName, ExpansionLimitException e, string ask, string yes) =>
        new("Large expansion",
            $"{archiveName} expands to more than {e.Factor.ToString("N0", CultureInfo.InvariantCulture)} times its size ({Amounts.Size(e.OutputBytes)} so far). Archives like this are sometimes made to fill the disk. {ask}",
            yes, "Stop");

    /// <summary>Memory in the units the questions use: "4 GiB", "1.8 GiB", "512 MiB".</summary>
    public static string GiB(long bytes) => bytes switch
    {
        < 1L << 30 => (bytes / 1048576.0).ToString("#,0.#", CultureInfo.InvariantCulture) + " MiB",
        _ => (bytes / 1073741824.0).ToString("#,0.#", CultureInfo.InvariantCulture) + " GiB",
    };

    /// <summary>The cost as the questions quote it: "Argon2id, 8 GiB, 4 passes" or "PBKDF2, 1,000 iterations".</summary>
    public static string CostText(KdfParameters p) => p.Algorithm switch
    {
        KdfAlgorithm.Pbkdf2Sha512 => $"PBKDF2, {Count(p.Iterations, "iteration", "iterations")}",
        KdfAlgorithm.Argon2id => $"Argon2id, {KiB(p.MemoryKiB)}, {Count(p.TimeCost, "pass", "passes")}",
        _ => p.Describe(),
    };

    private static string Count(long n, string one, string many) => n.ToString("N0", CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);

    private static string KiB(long kib) =>
        kib != 0 && kib % (1 << 20) == 0 ? (kib >> 20).ToString("N0", CultureInfo.InvariantCulture) + " GiB"
        : kib != 0 && kib % (1 << 10) == 0 ? (kib >> 10).ToString("N0", CultureInfo.InvariantCulture) + " MiB"
        : kib.ToString("N0", CultureInfo.InvariantCulture) + " KiB";
}
