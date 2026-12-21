using System.Globalization;
using System.Threading.Channels;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;

namespace Osmium.Tray.Platform;

/// <summary>
/// The tray process's log files: one a day in <see cref="AppPaths.LogDir"/> (<c>osmium-yyyyMMdd.log</c>), one line per
/// entry in <see cref="AppLog.Format"/>, the window's lines included (they arrive over the link). Lines are written by
/// one background writer, never on the thread that logs; a day's file stops at <see cref="MaxFileBytes"/> (one line says
/// so), and files older than <see cref="KeepDays"/> days are deleted. A file that cannot be written is skipped, never an
/// error.
/// </summary>
public static class LogFile
{
    /// <summary>How many days of log files are kept.</summary>
    public const int KeepDays = 14;

    /// <summary>The most one day's file grows to.</summary>
    public const long MaxFileBytes = 16L << 20;

    private static readonly object Lock = new();
    private static Channel<LogEntry>? _queue;
    private static Task? _writer;
    private static string? _fullDay;

    /// <summary>The file of <paramref name="day"/>.</summary>
    public static string PathOf(DateTime day) => Path.Combine(AppPaths.LogDir, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"osmium-{day:yyyyMMdd}.log"));

    /// <summary>Removes old files, writes the entries logged so far and sends every later entry to the writer.</summary>
    public static void Install()
    {
        DeleteOld(DateTime.Now);
        foreach (var e in AppLog.Snapshot()) WriteNow(e);
        _queue = Channel.CreateUnbounded<LogEntry>(new UnboundedChannelOptions { SingleReader = true });
        var reader = _queue.Reader;
        _writer = Task.Run(async () =>
        {
            DateTime day = DateTime.Now.Date;
            await foreach (var e in reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (e.Time.Date != day) { day = e.Time.Date; DeleteOld(e.Time); }
                WriteNow(e);
            }
        });
        AppLog.Sink = e => _queue.Writer.TryWrite(e);
    }

    /// <summary>Waits (at most <paramref name="timeout"/>) until the lines logged so far are written; the writer stops.</summary>
    public static void Flush(TimeSpan timeout)
    {
        AppLog.Sink = WriteNow;
        _queue?.Writer.TryComplete();
        try { _writer?.Wait(timeout); } catch (AggregateException) { }
    }

    /// <summary>Appends one entry at once (thread-safe), unless its day's file is full.</summary>
    public static void WriteNow(LogEntry entry)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogDir);
                string path = PathOf(entry.Time);
                // The file is looked at every time: a full day's file that was deleted or emptied takes lines again.
                var info = new FileInfo(path);
                if (info.Exists && info.Length >= MaxFileBytes)
                {
                    if (_fullDay != path)
                    {
                        _fullDay = path;
                        File.AppendAllText(path, AppLog.Format(entry with { Level = "warn", Message = "This day's log is full; later lines of the day are not written." }) + Environment.NewLine);
                    }
                    return;
                }
                if (_fullDay == path) _fullDay = null;
                File.AppendAllText(path, AppLog.Format(entry) + Environment.NewLine);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Deletes the day files older than <see cref="KeepDays"/> days before <paramref name="now"/> (only files named
    /// as Osmium names them).</summary>
    public static void DeleteOld(DateTime now)
    {
        try
        {
            if (!Directory.Exists(AppPaths.LogDir)) return;
            foreach (var f in Directory.EnumerateFiles(AppPaths.LogDir, "osmium-????????.log"))
            {
                string stamp = Path.GetFileNameWithoutExtension(f)["osmium-".Length..];
                if (DateTime.TryParseExact(stamp, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day < now.Date.AddDays(-KeepDays))
                    File.Delete(f);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
