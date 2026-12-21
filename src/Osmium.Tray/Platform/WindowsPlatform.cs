using System.Diagnostics;
using System.Runtime.Versioning;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Shell;
using Osmium.Tray.Host;
using Osmium.Tray.Host.Tray;

namespace Osmium.Tray.Platform;

/// <summary>The tray host's Windows services: the registry, Explorer, power, priority, the Recycle Bin and the menu. It
/// starts no program: a file is shown in Explorer through the shell's own call, not by starting <c>explorer.exe</c>.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsPlatform(TrayWindow window) : ITrayPlatform
{
    public IRecycler? Recycler { get; } = new ShellRecycler();

    public bool ApplyIntegration(OsmiumSettings s)
    {
        var features = ShellFeatures.None;
        if (s.Integration.ContextMenu) features |= ShellFeatures.ContextMenu;
        if (s.Integration.FileAssociation) features |= ShellFeatures.Association;
        if (s.General.StartWithWindows) features |= ShellFeatures.Startup; // Remove() also deletes the Run value
        Registration.Remove("user");
        int rc = features == ShellFeatures.None ? 0 : Registration.Apply("user", features, s.Integration.QuickProfiles);
        AppLog.Info($"Explorer integration ({features})");
        return rc == 0;
    }

    public void SetStartup(bool enabled) => Registration.SetStartup(enabled);

    public unsafe void Reveal(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        if (Native.SHParseDisplayName(Path.GetFullPath(path), 0, out nint pidl, 0, out _) != 0 || pidl == 0)
        {
            AppLog.Warn("Explorer could not show " + path);
            return;
        }
        try { _ = Native.SHOpenFolderAndSelectItems(pidl, 0, null, 0); }
        finally { Native.CoTaskMemFree(pidl); }
    }

    public bool OnBattery => Native.GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;

    public void SetBusy(bool busy, PriorityLevel priority, bool keepAwake)
    {
        Native.SetThreadExecutionState(KeepAwake.ExecutionState(busy, keepAwake));
        try
        {
            Process.GetCurrentProcess().PriorityClass = busy
                ? priority switch { PriorityLevel.Idle => ProcessPriorityClass.Idle, PriorityLevel.BelowNormal => ProcessPriorityClass.BelowNormal, _ => ProcessPriorityClass.Normal }
                : ProcessPriorityClass.Normal;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    public void ShowMenu(IReadOnlyList<TrayMenuItem> items, int x, int y) => NativeMenu.Show(window.Handle, items, x, y);

    public void ApplyMenuTheme() => DarkMenus.Apply();

    public void ShowError(string text) => Native.MessageBox(0, text, "Osmium", Native.MbOk | Native.MbIconError | Native.MbSetForeground);
}

/// <summary>The keep-awake request as data, the same on every system (only <see cref="WindowsPlatform"/> sends it).</summary>
internal static class KeepAwake
{
    /// <summary>The execution state to ask Windows for: the system stays awake only while busy with Keep awake on;
    /// every other call clears that request (the queue emptied, or Keep awake was turned off during a job).</summary>
    internal static uint ExecutionState(bool busy, bool keepAwake) =>
        busy && keepAwake ? Native.EsContinuous | Native.EsSystemRequired : Native.EsContinuous;
}
