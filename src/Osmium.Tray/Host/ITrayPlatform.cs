using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;
using Osmium.Tray.Host.Tray;

namespace Osmium.Tray.Host;

/// <summary>
/// What the tray host asks of Windows beyond the icon: the Explorer integration and Start with Windows in the registry,
/// showing a file in Explorer, the power state, the process's priority while jobs run, the Recycle Bin, and the native
/// menu. The Windows implementation is <c>Platform.WindowsPlatform</c>; tests use <see cref="RecordingPlatform"/>.
/// </summary>
public interface ITrayPlatform
{
    /// <summary>Re-registers the per-user Explorer integration from <paramref name="settings"/>; false when it failed.</summary>
    bool ApplyIntegration(OsmiumSettings settings);

    /// <summary>Adds or removes the Start with Windows entry.</summary>
    void SetStartup(bool enabled);

    /// <summary>Shows <paramref name="path"/> selected in Explorer (a folder: opens it).</summary>
    void Reveal(string path);

    /// <summary>Whether the PC runs on battery.</summary>
    bool OnBattery { get; }

    /// <summary>Jobs started or all ended: the process's priority and keeping the PC awake follow the settings.</summary>
    void SetBusy(bool busy, PriorityLevel priority, bool keepAwake);

    /// <summary>Moves originals to the Recycle Bin (null: originals always stay).</summary>
    IRecycler? Recycler { get; }

    /// <summary>Shows the native menu of <paramref name="items"/> at a screen point and runs the item chosen.</summary>
    void ShowMenu(IReadOnlyList<TrayMenuItem> items, int x, int y);

    /// <summary>The system's theme or contrast changed: the menu follows it.</summary>
    void ApplyMenuTheme();

    /// <summary>A native error box (the window process may be what failed).</summary>
    void ShowError(string text);
}

/// <summary>A platform for tests: records each call as a line and does nothing else.</summary>
internal sealed class RecordingPlatform : ITrayPlatform
{
    private readonly List<string> _calls = [];

    public IReadOnlyList<string> Calls { get { lock (_calls) return _calls.ToList(); } }

    /// <summary>The items of the last menu shown.</summary>
    public IReadOnlyList<TrayMenuItem>? LastMenu { get; private set; }

    public bool OnBattery { get; set; }
    public IRecycler? Recycler => null;

    private void Record(string line) { lock (_calls) _calls.Add(line); }

    public bool ApplyIntegration(OsmiumSettings settings) { Record("integration"); return true; }
    public void SetStartup(bool enabled) => Record("startup: " + enabled);
    public void Reveal(string path) => Record("reveal: " + path);
    public void SetBusy(bool busy, PriorityLevel priority, bool keepAwake) => Record($"busy: {busy} keep awake: {keepAwake}");
    public void ShowMenu(IReadOnlyList<TrayMenuItem> items, int x, int y) { LastMenu = items; Record("menu"); }
    public void ApplyMenuTheme() => Record("menu theme");
    public void ShowError(string text) => Record("error: " + text);
}
