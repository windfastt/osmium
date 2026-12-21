using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;

namespace Osmium.Ui.Host;

/// <summary>
/// The LZMA and Zstandard encoders of the window process, which compresses only in the Lab: chosen once, before the
/// Lab's first run, as the tray process chose them for its jobs (Use only the built-in encoders, or a crash in a native
/// encoder), so that the Lab measures what jobs produce. The window keeps a crash marker of its own while a native
/// encode runs: if the Lab's native code ends the window, its next start uses the built-in encoders in the Lab.
/// </summary>
public sealed class WindowEncoders(EncoderChoice choice)
{
    private Task? _chosen;

    /// <summary>The window's marker file, beside the tray process's (<see cref="EncoderChoice.DefaultMarkerPath"/>).</summary>
    public static string DefaultMarkerPath => Path.Combine(AppPaths.Local, "encoding-window.state");

    /// <summary>Chooses the encoders the first time; later calls wait for that choice. Call on the UI thread.</summary>
    public Task ChooseAsync(HostLink host) => _chosen ??= ChooseCoreAsync(host);

    private async Task ChooseCoreAsync(HostLink host)
    {
        string? reason;
        try
        {
            reason = host.Connected && await host.RequestAsync(new EncodersRequest()) is EncodersReply r
                ? r.BuiltInReason
                : BySetting(host);
        }
        catch (Exception e) when (e is HostUnavailableException or IOException or ObjectDisposedException)
        {
            reason = BySetting(host); // the tray went while asked
        }
        string? notice;
        try { notice = choice.Apply(reason); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("The Lab's encoder choice could not be read: " + e.Message);
            return;
        }
        if (notice is not null)
            AppLog.Warn("Osmium's window closed unexpectedly while the Lab was compressing. Until it starts again, the Lab uses the built-in encoders.");
    }

    private static string? BySetting(HostLink host) =>
        host.Settings.Current.Compression.BuiltInEncodersOnly ? EncoderChoice.SettingReason : null;
}
