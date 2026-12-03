using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;

namespace Osmium.Tray.Platform;

/// <summary>
/// The tray process's log file: one file a day in <see cref="AppPaths.LogDir"/> (<c>osmium-yyyyMMdd.log</c>), one line
/// per entry in <see cref="AppLog.Format"/>, the window's lines included (they arrive over the link). Installed as
/// <see cref="AppLog.Sink"/>; a file that cannot be written is skipped, never an error.
/// </summary>
public static class LogFile
{
    private static readonly object Lock = new();

    /// <summary>The file of <paramref name="day"/>.</summary>
    public static string PathOf(DateTime day) => Path.Combine(AppPaths.LogDir, $"osmium-{day:yyyyMMdd}.log");

    /// <summary>Writes the entries logged so far and makes every later entry go to the file of its day.</summary>
    public static void Install()
    {
        foreach (var e in AppLog.Snapshot()) Write(e);
        AppLog.Sink = Write;
    }

    /// <summary>Appends one entry (thread-safe).</summary>
    public static void Write(LogEntry entry)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogDir);
                File.AppendAllText(PathOf(entry.Time), AppLog.Format(entry) + Environment.NewLine);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
