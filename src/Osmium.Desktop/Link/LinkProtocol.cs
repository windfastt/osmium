namespace Osmium.Desktop.Link;

/// <summary>
/// The link between the tray process (<c>Osmium.App.exe</c>, the server) and the window process
/// (<c>Osmium.Window.exe</c>, the client): a second named pipe beside <see cref="Ipc.IpcProtocol"/>'s, for the current
/// user only, one connected window at a time. Messages are length-prefixed JSON of the kinds in
/// <see cref="LinkMessage"/>, written through <see cref="LinkJson"/> (compile-time metadata), at most
/// <see cref="MaxMessage"/> bytes each.
/// </summary>
public static class LinkProtocol
{
    /// <summary>The protocol's version; both ends refuse a peer with another one.</summary>
    public const int Version = 1;

    /// <summary>The largest message either end sends or accepts. The receiver checks the length before it allocates;
    /// the sender checks it before it sends (an oversized message is a bug: logged with its kind and size, never sent).</summary>
    public const int MaxMessage = 4 << 20;

    /// <summary>The most bytes of list items one state page carries; the last page is marked.</summary>
    public const int MaxPage = 256 << 10;

    /// <summary>Field caps in UTF-8 bytes: names and paths, log messages, and the left-out lines of a job snapshot.</summary>
    public const int MaxName = 4 << 10, MaxLogMessage = 8 << 10, MaxLeftOutLine = 1 << 10, MaxLeftOutLines = 200;

    /// <summary>Running jobs' progress is sent at most this often (the latest wins); state changes are never coalesced.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>The tray asks every <see cref="HeartbeatInterval"/>; without an answer for <see cref="NotResponding"/>
    /// while a question is pending, the window counts as not responding.</summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5), NotResponding = TimeSpan.FromSeconds(15);

    /// <summary>A started window process that has not completed the handshake by then counts as a failed start.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long the window process stays after its last window or dialog closed (a reopen inside it is instant).</summary>
    public static readonly TimeSpan Linger = TimeSpan.FromMinutes(3);

    /// <summary>The link's pipe for a user and Windows session, beside <see cref="Ipc.IpcProtocol.PipeName"/>.</summary>
    public static string PipeName(string userKey, int sessionId) => Ipc.IpcProtocol.PipeName(userKey, sessionId) + ".link";

    /// <summary>A self-test or probe run's own pipe, so that it never reaches an Osmium the user runs.</summary>
    public static string SelfTestPipeName(Guid run) => $"Osmium.SelfTest.{run:N}.link";

    /// <summary>
    /// The answer a tray request gets when the window cannot answer it (it ended, stopped responding or was never
    /// started): the default that writes nothing. A question answers no (No, Stop, Cancel, Keep running), a password
    /// prompt and a picker count as cancelled, and a list of names is empty. Null for requests without an answer.
    /// </summary>
    public static LinkMessage? SafeOutcome(LinkMessage request) => request switch
    {
        AskQuestion => new AskQuestionReply(false),
        AskPasswordRequest => new PasswordAnswer(null),
        PickRequest => new PickReply([]),
        UnsavedPagesRequest or RunningOperationsRequest => new NamesReply([]),
        _ => null,
    };

    /// <summary>Whether a request waits for the user (a question, a password prompt or a picker).</summary>
    public static bool IsQuestion(LinkMessage request) => request is AskQuestion or AskPasswordRequest or PickRequest;

    /// <summary>Paths split into lists of at most <see cref="MaxPage"/> bytes, so that an Explorer burst of thousands of
    /// long paths is sent as several messages.</summary>
    public static IEnumerable<IReadOnlyList<string>> PathChunks(IEnumerable<string> paths)
    {
        var chunk = new List<string>();
        int bytes = 0;
        foreach (var p in paths)
        {
            int size = System.Text.Encoding.UTF8.GetByteCount(p) * 2 + 8; // JSON may escape characters
            if (chunk.Count > 0 && bytes + size > MaxPage) { yield return chunk; chunk = []; bytes = 0; }
            chunk.Add(p);
            bytes += size;
        }
        if (chunk.Count > 0) yield return chunk;
    }

    /// <summary>Caps <paramref name="text"/> at <paramref name="maxBytes"/> UTF-8 bytes: cut on a character boundary and
    /// ended with "…" and the number of bytes left out. Text within the cap is returned as it is.</summary>
    public static string Cap(string text, int maxBytes)
    {
        int bytes = System.Text.Encoding.UTF8.GetByteCount(text);
        if (bytes <= maxBytes) return text;
        var sb = new System.Text.StringBuilder();
        int used = 0, budget = Math.Max(0, maxBytes - 32);
        foreach (var rune in text.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > budget) break;
            sb.Append(rune.ToString());
            used += rune.Utf8SequenceLength;
        }
        return sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"… ({bytes - used:N0} bytes left out)").ToString();
    }
}
