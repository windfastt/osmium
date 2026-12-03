namespace Osmium.Desktop.Link;

/// <summary>
/// Osmium's log, shared by both processes: the levels, the line format and the last 2,000 entries in memory. Where
/// the lines go is the process's choice (<see cref="Sink"/>): the tray process writes the daily file, the window
/// process forwards its lines over the link and keeps them here while the link is down. Thread-safe.
/// </summary>
public static class AppLog
{
    /// <summary>How many entries are kept in memory.</summary>
    public const int Capacity = 2000;

    private static readonly LinkedList<LogEntry> Entries = new();
    private static readonly object Lock = new();

    /// <summary>Raised after an entry was added (on the thread that logged it).</summary>
    public static event Action? Changed;

    /// <summary>Receives every entry after it was added (the file writer or the link's forwarder); null: memory only.</summary>
    public static Action<LogEntry>? Sink { get; set; }

    public static void Info(string message) => Add("info", message);
    public static void Warn(string message) => Add("warn", message);
    public static void Error(string message) => Add("error", message);

    /// <summary>Adds an entry with a given level, for lines that come from the other process.</summary>
    public static void Add(LogEntry entry)
    {
        lock (Lock)
        {
            Entries.AddLast(entry);
            while (Entries.Count > Capacity) Entries.RemoveFirst();
        }
        try { Sink?.Invoke(entry); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Changed?.Invoke();
    }

    private static void Add(string level, string message) =>
        Add(new LogEntry(DateTime.Now, level, LinkProtocol.Cap(message, LinkProtocol.MaxLogMessage)));

    /// <summary>The entries in memory, oldest first.</summary>
    public static IReadOnlyList<LogEntry> Snapshot() { lock (Lock) return Entries.ToList(); }

    /// <summary>A line as the log file has it: "HH:mm:ss.fff [level] message".</summary>
    public static string Format(LogEntry e) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{e.Time:HH:mm:ss.fff} [{e.Level}] {e.Message}");

    /// <summary>Tests: empties the memory and removes the sink.</summary>
    internal static void Reset()
    {
        lock (Lock) Entries.Clear();
        Sink = null;
    }
}
