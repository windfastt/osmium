using System.Diagnostics;
using System.Globalization;
using Osmium.Core.Codecs.Native;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Jobs;

/// <summary>
/// Chooses the encoders for the app's process when its first job starts (never at app start, and before anything
/// reads the engine fingerprint, which fixes the choice), and keeps the crash marker: a small file under the user's
/// Local data folder that exists while a native encode runs. A crash in native code ends the process before anything
/// can be caught, so a marker left by a process that is gone means the last run ended that way; the next run then uses
/// the built-in encoders and says why, once, in the first job's warnings.
/// </summary>
public sealed class EncoderChoice
{
    public const string CrashReason = "Osmium closed unexpectedly while compressing";
    public const string CrashNotice = "Osmium closed unexpectedly while compressing. Until you restart it, it uses its built-in encoders.";
    public const string SettingReason = "Use only the built-in encoders is on (Settings, Compression)";

    private readonly string _marker;
    private readonly Func<bool> _isDecided;
    private readonly Action<EncoderMode, string> _configure;
    private readonly Func<int, long, bool> _processAlive;

    /// <param name="markerPath">The marker file; <see cref="DefaultMarkerPath"/> in the app.</param>
    /// <param name="isDecided">Tests only: whether the process's encoders are already fixed.</param>
    /// <param name="configure">Tests only: what chooses the encoders (NativeEncoders.Configure).</param>
    /// <param name="processAlive">Tests only: whether the process with this id and start time (UTC ticks) still runs.</param>
    public EncoderChoice(string markerPath, Func<bool>? isDecided = null, Action<EncoderMode, string>? configure = null,
        Func<int, long, bool>? processAlive = null)
    {
        _marker = markerPath;
        _isDecided = isDecided ?? (() => NativeEncoders.IsDecided);
        _configure = configure ?? ((mode, reason) => NativeEncoders.Configure(mode, reason));
        _processAlive = processAlive ?? ProcessAlive;
    }

    /// <summary>The marker file, per user, under the Local data folder.</summary>
    public static string DefaultMarkerPath => Path.Combine(AppPaths.Local, "encoding.state");

    /// <summary>
    /// Chooses the encoders from the crash marker and the setting, and from then on keeps the marker while a native
    /// encode runs. Returns the notice for the job's warnings when a crash was found, or null. Nothing is chosen when
    /// the encoders are already fixed for this process.
    /// </summary>
    public string? Apply(bool builtInEncodersOnly) => Apply(builtInEncodersOnly ? SettingReason : null);

    /// <summary>
    /// As <see cref="Apply(bool)"/>, with the reason the built-in encoders are to be used (null: the native ones may
    /// be). The window process passes the reason the tray process gave, so that its Lab uses the jobs' encoders.
    /// </summary>
    public string? Apply(string? builtInReason)
    {
        string? notice = null;
        bool crashed = LeftByACrash();
        if (!_isDecided())
        {
            try
            {
                if (crashed)
                {
                    _configure(EncoderMode.Managed, CrashReason);
                    notice = CrashNotice;
                }
                else if (builtInReason is not null) _configure(EncoderMode.Managed, builtInReason);
            }
            catch (InvalidOperationException) { }   // fixed in the meantime by another thread: nothing to choose
        }
        NativeEncoders.NativeEncodeRunning = running => { if (running) WriteMarker(); else DeleteMarker(); };
        return notice;
    }

    /// <summary>A marker left by a process that is gone, or not as Osmium writes it: deleted, and true. A marker of a
    /// running process (another Osmium of this user) stays, and so does one that cannot be read.</summary>
    internal bool LeftByACrash()
    {
        string[] lines;
        try { lines = File.ReadAllLines(_marker); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        bool parsed = lines.Length >= 2
            && int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
            && long.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out long started)
            && _processAlive(pid, started);
        if (parsed) return false;
        DeleteMarker();
        return true;
    }

    private void WriteMarker()
    {
        using var self = Process.GetCurrentProcess();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_marker))!);
        string tmp = _marker + ".tmp";
        File.WriteAllText(tmp, string.Create(CultureInfo.InvariantCulture,
            $"{Environment.ProcessId}\n{self.StartTime.ToUniversalTime().Ticks}\nnative encode running\n"));
        File.Move(tmp, _marker, overwrite: true);
    }

    private void DeleteMarker()
    {
        try { File.Delete(_marker); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The process with this id still runs and started at this time (to the second; an id is reused).</summary>
    private static bool ProcessAlive(int pid, long startedUtcTicks)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return Math.Abs(p.StartTime.ToUniversalTime().Ticks - startedUtcTicks) < TimeSpan.TicksPerSecond;
        }
        catch (ArgumentException) { return false; }                     // no such process
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }  // cannot tell
    }
}
