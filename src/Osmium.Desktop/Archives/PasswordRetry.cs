using Osmium.Core.Archives;
using Osmium.Core.Container;

namespace Osmium.Desktop.Archives;

/// <summary>Opens an archive again with a fresh password callback (the page passes one that asks through the host).</summary>
public delegate IArchiveSource SourceFactory(Func<string?> password, CancellationToken ct);

/// <summary>
/// A password callback that remembers its answer, so the password that worked can be kept while the archive is shown.
/// The source calls it at most once.
/// </summary>
public sealed class PasswordBox(Func<string?> ask)
{
    public int Asked { get; private set; }
    public string? Given { get; private set; }

    public string? Answer()
    {
        Asked++;
        Given = ask();
        return Given;
    }

    /// <summary>A box that answers with a password already known (no prompt), or asks when there is none.</summary>
    public static PasswordBox Known(string? password, Func<string?> ask) => new(() => password ?? ask());
}

/// <summary>What the file looked like when it was opened, to tell whether a reopen still shows the same archive.</summary>
public sealed record ArchiveStamp(long Length, DateTime LastWriteUtc)
{
    public static ArchiveStamp Of(string path)
    {
        var info = new FileInfo(path);
        return new ArchiveStamp(info.Length, info.LastWriteTimeUtc);
    }

    /// <summary>
    /// Whether <paramref name="reopened"/> is the archive that was shown: the same file length and last-write time, and
    /// every index in <paramref name="indices"/> still names an entry with the same path and kind.
    /// </summary>
    public bool Same(string path, IReadOnlyList<ArchiveItem> shown, IArchiveSource reopened, IEnumerable<int> indices)
    {
        ArchiveStamp now;
        try { now = Of(path); }
        catch (IOException) { return false; }
        if (now != this || reopened.FileLength != Length) return false;
        var items = reopened.Items;
        foreach (int i in indices)
        {
            if (i < 0 || i >= shown.Count) return false;
            if (!reopened.ItemsComplete) continue; // a stream format lists as it goes; the stamp decides
            if (i >= items.Count || items[i].Path != shown[i].Path || items[i].IsDirectory != shown[i].IsDirectory) return false;
        }
        return true;
    }
}

/// <summary>How an operation under <see cref="PasswordRetry"/> ended.</summary>
public enum RetryStatus { Done, WrongPassword, Cancelled, Changed }

/// <summary>The outcome: the operation's value when done, the source to keep using (a reopened one after a retry), and
/// the password that worked when one was asked for.</summary>
public sealed record RetryOutcome<T>(RetryStatus Status, T? Value, IArchiveSource? Source, string? Password, int Attempts)
{
    /// <summary>The banner text for a failed outcome of an operation that writes files.</summary>
    public string? Message => Status switch
    {
        RetryStatus.WrongPassword => "Wrong password. Nothing was extracted.",
        RetryStatus.Changed => ArchiveChangedText,
        _ => null,
    };

    public const string ArchiveChangedText = "The archive changed since it was opened";
}

/// <summary>
/// One retry rule for every operation of the page that may meet a wrong password (opening a file, drag-out, Ctrl+C):
/// on <see cref="WrongPasswordException"/> it reports the rejection (the host forgets the cached password and its next
/// prompt says "Wrong password for … Try again."), disposes the source, opens the archive again with a fresh password
/// callback, checks that the reopened archive is the one shown, and runs the operation again: at most
/// <see cref="MaxAttempts"/> attempts in total. A cancelled prompt (<see cref="PasswordRequiredException"/>) stops at
/// once. <see cref="ExpansionLimitException"/> and every other exception go to the caller. Runs on a worker thread.
/// </summary>
public static class PasswordRetry
{
    public const int MaxAttempts = 3;

    /// <param name="source">The page's open source.</param>
    /// <param name="operation">The operation; it runs on <paramref name="source"/> or on a reopened source.</param>
    /// <param name="reopen">Opens the archive again with a fresh password callback.</param>
    /// <param name="ask">Asks for a password (the host's prompt).</param>
    /// <param name="rejected">Called after each wrong password, before the next prompt.</param>
    /// <param name="sameArchive">Whether a reopened source still shows the archive as it was shown.</param>
    /// <param name="first">The password box the source was opened with (its answer is reported when the first attempt
    /// works); null when none was asked yet.</param>
    public static RetryOutcome<T> Run<T>(IArchiveSource source, Func<IArchiveSource, T> operation, SourceFactory reopen,
        Func<string?> ask, Action rejected, Func<IArchiveSource, bool> sameArchive, PasswordBox? first, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        var current = source;
        var box = first;
        int attempt = 1;
        while (true)
        {
            try
            {
                var value = operation(current);
                return new RetryOutcome<T>(RetryStatus.Done, value, current, box?.Given, attempt);
            }
            catch (WrongPasswordException)
            {
                rejected();
                current.Dispose();
            }
            catch (PasswordRequiredException)
            {
                // A refused prompt stays spent on this source (rule 5): the page opens the archive again next time.
                current.Dispose();
                return new RetryOutcome<T>(RetryStatus.Cancelled, default, null, null, attempt);
            }
            // Opening again may itself check the password (an encrypted file list): a wrong one there is an attempt too.
            while (true)
            {
                if (attempt >= MaxAttempts) return new RetryOutcome<T>(RetryStatus.WrongPassword, default, null, null, attempt);
                attempt++;
                box = new PasswordBox(ask);
                try
                {
                    current = reopen(box.Answer, ct);
                    break;
                }
                catch (WrongPasswordException) { rejected(); }
                catch (PasswordRequiredException) { return new RetryOutcome<T>(RetryStatus.Cancelled, default, null, null, attempt); }
            }
            if (!sameArchive(current))
            {
                current.Dispose();
                return new RetryOutcome<T>(RetryStatus.Changed, default, null, null, attempt);
            }
        }
    }
}
