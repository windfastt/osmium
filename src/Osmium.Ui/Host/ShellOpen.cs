namespace Osmium.Ui.Host;

/// <summary>
/// Opening a file, a folder or an <c>https</c> link the user chose from the About dialog (a licence file in the program
/// folder, the project's page) with the program the user set for it: <c>ShellExecuteExW</c> through
/// <see cref="ShellStart"/>, with the Windows folder as the working folder.
/// </summary>
internal static class ShellOpen
{
    /// <summary>Opens <paramref name="target"/>: a whole path that exists, or an <c>https</c> URL. False when refused or
    /// when Windows could not open it (logged).</summary>
    public static bool Open(string target)
    {
        bool url = Uri.TryCreate(target, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;
        bool file = !url && Path.IsPathFullyQualified(target) && (File.Exists(target) || Directory.Exists(target));
        if (!url && !file)
        {
            Desktop.Link.AppLog.Warn("Not opened (neither an existing file nor an https link): " + target);
            return false;
        }
        if (!OperatingSystem.IsWindows()) return false;
        int error = ShellStart.Execute(RequestFor(target));
        if (error == 0) return true;
        Desktop.Link.AppLog.Warn($"Windows could not open {target} (error {error}).");
        return false;
    }

    /// <summary>What opening <paramref name="target"/> hands to the shell: the "open" verb, no error box of the shell's
    /// own, and the Windows folder as the working folder.</summary>
    internal static ShellStart.Request RequestFor(string target) => ShellStart.For(target, NoUi, ShellStart.WorkingFolder);

    private const uint NoUi = 0x00000400; // SEE_MASK_FLAG_NO_UI
}
