namespace Osmium.Desktop.Archives;

/// <summary>
/// Which files Osmium asks about before opening them from an archive: programs, scripts, and files that run code or
/// reach the network when opened. Decided on the real final extension, after the trailing dots and spaces Windows
/// ignores ("a.pdf .exe. " is an .exe). On Windows the page also asks the system (AssocIsDangerous).
/// </summary>
public static class OpenSafety
{
    private static readonly HashSet<string> Dangerous = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".pif", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".hta", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle", ".msp", ".lnk", ".url", ".reg", ".jar", ".cpl",
        ".chm", ".msc", ".scf", ".library-ms", ".searchconnector-ms", ".settingcontent-ms", ".appref-ms", ".application",
        ".rdp", ".diagcab", ".iso", ".img", ".vhd", ".vhdx", ".xll", ".inf", ".gadget",
    };

    /// <summary>Every extension on the list, lower case with the dot.</summary>
    public static IReadOnlyCollection<string> Extensions => Dangerous;

    /// <summary>The extension Windows acts on: the last one after trailing dots and spaces are trimmed (lower case).</summary>
    public static string FinalExtension(string fileName)
    {
        string name = Path.GetFileName(fileName.Replace('/', '\\').Split('\\')[^1]).TrimEnd('.', ' ');
        int dot = name.LastIndexOf('.');
        return dot < 0 ? "" : name[dot..].ToLowerInvariant();
    }

    /// <summary>Whether opening <paramref name="finalFileName"/> needs the warning.</summary>
    public static bool NeedsWarning(string finalFileName) => Dangerous.Contains(FinalExtension(finalFileName));
}
