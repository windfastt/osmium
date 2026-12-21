using System.Runtime.Versioning;
using Microsoft.Win32;
using Osmium.Desktop.Link;
using Osmium.Desktop.Shell;

namespace Osmium.Tray.Platform;

/// <summary>Applies or removes the Explorer integration plan (HKCU for per-user installs, HKLM for all-users), and the
/// Start with Windows entry, which is always the user's own (HKCU). Removing the all-users integration also removes an
/// all-users Run value an earlier version wrote.</summary>
[SupportedOSPlatform("windows")]
internal static class Registration
{
    private static RegistryKey Root(string? scope) => scope == "machine" ? Registry.LocalMachine : Registry.CurrentUser;

    /// <summary>The program the verbs run: this executable, <c>Osmium.App.exe</c>.</summary>
    private static string Exe => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ProgramFiles.Tray);

    public static int Apply(string? scope, ShellFeatures features, IEnumerable<string> quickProfiles)
    {
        try
        {
            string icon = Path.Combine(AppContext.BaseDirectory, "icons", "archive.ico");
            var root = Root(scope);
            foreach (var v in ShellRegistrationPlan.Build(Exe, icon, ShellRegistrationPlan.ForScope(scope, features), quickProfiles))
            {
                using var k = root.CreateSubKey(v.Key, writable: true);
                k.SetValue(v.Name ?? "", v.Value);
            }
            Native.SHChangeNotify(0x08000000, 0, 0, 0); // SHCNE_ASSOCCHANGED
            return 0;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            AppLog.Error("registration failed: " + e.Message);
            return 3;
        }
    }

    public static int Remove(string? scope)
    {
        var root = Root(scope);
        foreach (var key in ShellRegistrationPlan.OwnedKeys)
            try { root.DeleteSubKeyTree(key, throwOnMissingSubKey: false); } catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        try
        {
            using (var osa = root.OpenSubKey($@"{ShellRegistrationPlan.Classes}\.osa", writable: true))
                if (osa?.GetValue("") as string == ShellRegistrationPlan.ProgId) osa.DeleteValue("", throwOnMissingValue: false);
            using var run = root.OpenSubKey(ShellRegistrationPlan.RunKey, writable: true);
            run?.DeleteValue(ShellRegistrationPlan.RunValue, throwOnMissingValue: false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        Native.SHChangeNotify(0x08000000, 0, 0, 0);
        return 0;
    }

    public static void SetStartup(bool enabled)
    {
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(ShellRegistrationPlan.RunKey, writable: true);
            if (enabled) run.SetValue(ShellRegistrationPlan.RunValue, $"\"{Exe}\" --tray");
            else run.DeleteValue(ShellRegistrationPlan.RunValue, throwOnMissingValue: false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { AppLog.Error("startup setting: " + e.Message); }
    }

    /// <summary>Whether the taskbar is light (its glyphs follow the taskbar's setting, which can differ from apps').</summary>
    public static bool TaskbarIsLight()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is int v && v == 1; }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return false; }
    }
}
