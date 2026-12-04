using Osmium.Core.Archives;
using Osmium.Core.Planning;

namespace Osmium.Desktop.Shell;

[Flags]
public enum ShellFeatures { None = 0, ContextMenu = 1, Association = 2, Startup = 4, All = ContextMenu | Association | Startup }

/// <summary>A registry value relative to the hive root (HKCU or HKLM). Name null = default value.</summary>
public sealed record RegistryValue(string Key, string? Name, string Value);

/// <summary>
/// The Explorer integration as data (snapshot-testable on Linux). The Windows app applies it under HKCU (per-user
/// install) or HKLM (all-users install, without the Run value: <see cref="ForScope"/>) and the uninstaller removes
/// exactly <see cref="OwnedKeys"/>.
/// No COM shell extension: classic verbs (Windows 11 shows them under "Show more options").
/// </summary>
public static class ShellRegistrationPlan
{
    public const string ProgId = "Osmium.Archive";
    public const string Classes = @"Software\Classes";
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunValue = "Osmium";

    /// <summary>Every archive extension any version of Osmium registered a menu for. It only grows: upgrades and the
    /// uninstaller remove the keys of every extension in it.</summary>
    public static IReadOnlyList<string> ArchiveExtensionsEverRegistered { get; } =
        [".osa", ".zip", ".7z", ".tar", ".gz", ".tgz", ".tbz", ".tbz2", ".bz2", ".xz", ".txz", ".zst", ".tzst"];

    /// <summary>The features <paramref name="scope"/> may register: Start with Windows is a per-user Run value, so an
    /// all-users ("machine") registration never writes one under HKLM.</summary>
    public static ShellFeatures ForScope(string? scope, ShellFeatures features) =>
        scope == "machine" ? features & ~ShellFeatures.Startup : features;

    /// <summary>The key of an extension's Osmium menu (never the extension's own default value or open-with keys).</summary>
    public static string MenuKey(string extension) => $@"{Classes}\SystemFileAssociations\{extension}\shell\Osmium";

    public static IReadOnlyList<string> OwnedKeys { get; } =
    [
        $@"{Classes}\{ProgId}",
        $@"{Classes}\*\shell\Osmium",
        $@"{Classes}\Directory\shell\Osmium",
        $@"{Classes}\Directory\Background\shell\Osmium",
        $@"{Classes}\.osa\OpenWithProgids",
        .. ArchiveExtensionsEverRegistered.Select(MenuKey),
    ];

    /// <summary>The distinct last extensions of <paramref name="archiveExtensions"/> other than .osa (".tar.gz" counts
    /// as ".gz"): each gets one Osmium menu.</summary>
    public static IReadOnlyList<string> MenuExtensions(IEnumerable<string> archiveExtensions) =>
        archiveExtensions.Select(e => Path.GetExtension(e).ToLowerInvariant()).Where(e => e.Length > 1 && e != ".osa").Distinct().ToList();

    /// <summary>The integration for every archive type Osmium reads (<see cref="ArchiveSources.Extensions"/>).</summary>
    public static List<RegistryValue> Build(string exe, string archiveIcon, ShellFeatures features, IEnumerable<string> quickProfiles) =>
        Build(exe, archiveIcon, features, quickProfiles, ArchiveSources.Extensions);

    /// <summary>
    /// The integration as registry values. Files and folders get one "Osmium" submenu; every other archive type
    /// Osmium reads gets its own submenu under SystemFileAssociations (Open in Osmium, Extract here, Extract to folder,
    /// Test archive, Add to archive…), and the files' submenu is hidden for them, so each file shows exactly one.
    /// Never writes a foreign extension's default value, OpenWithProgids, FileExts or UserChoice: double-clicking a
    /// ZIP keeps opening what it opened before. Quick-compress profiles that are not known profile names are skipped.
    /// </summary>
    public static List<RegistryValue> Build(string exe, string archiveIcon, ShellFeatures features, IEnumerable<string> quickProfiles,
        IEnumerable<string> archiveExtensions)
    {
        var v = new List<RegistryValue>();
        var menus = MenuExtensions(archiveExtensions);
        string q(string s) => $"\"{s}\"";
        string cmd(string args) => $"{q(exe)} {args}";

        if (features.HasFlag(ShellFeatures.Association))
        {
            v.Add(new($@"{Classes}\.osa", null, ProgId));
            v.Add(new($@"{Classes}\.osa", "Content Type", "application/x-osmium-archive"));
            v.Add(new($@"{Classes}\.osa", "PerceivedType", "compressed"));
            v.Add(new($@"{Classes}\.osa\OpenWithProgids", ProgId, ""));
            v.Add(new($@"{Classes}\{ProgId}", null, "Osmium Archive"));
            v.Add(new($@"{Classes}\{ProgId}\DefaultIcon", null, q(archiveIcon)));
            v.Add(new($@"{Classes}\{ProgId}\shell", null, "open"));
            AddVerb(v, $@"{Classes}\{ProgId}\shell\open", "Open with Osmium", cmd("--shell open \"%1\""), exe);
            AddVerb(v, $@"{Classes}\{ProgId}\shell\extracthere", "Extract here", cmd("--shell extract-here \"%1\""), exe);
            AddVerb(v, $@"{Classes}\{ProgId}\shell\extractto", "Extract to folder", cmd("--shell extract-to \"%1\""), exe);
            AddVerb(v, $@"{Classes}\{ProgId}\shell\test", "Test archive", cmd("--shell test \"%1\""), exe);
        }
        if (features.HasFlag(ShellFeatures.ContextMenu))
        {
            foreach (var root in new[] { $@"{Classes}\*\shell\Osmium", $@"{Classes}\Directory\shell\Osmium" })
            {
                v.Add(new(root, "MUIVerb", "Osmium"));
                v.Add(new(root, "SubCommands", ""));
                v.Add(new(root, "Icon", $"{q(exe)},0"));
                v.Add(new(root, "MultiSelectModel", "Player"));
                if (root.Contains(@"\*\"))
                    v.Add(new(root, "AppliesTo", string.Join(" AND ", new[] { ".osa" }.Concat(menus).Select(e => "NOT System.FileExtension:=" + e))));
                AddVerb(v, $@"{root}\shell\10add", "Add to archive…", cmd("--shell compress-dialog \"%1\""), exe);
                int n = 20;
                foreach (var safe in KnownProfiles(quickProfiles))
                {
                    AddVerb(v, $@"{root}\shell\{n}quick{safe}", $"Compress to .osa ({char.ToUpperInvariant(safe[0])}{safe[1..]})",
                        cmd($"--shell compress-quick --profile {safe} \"%1\""), exe);
                    n++;
                }
                AddVerb(v, $@"{root}\shell\30zip", "Compress to ZIP", cmd("--shell zip \"%1\""), exe);
            }
            // "%V." so a drive root ("C:\") arrives as "C:\." and not as a broken quote.
            AddVerb(v, $@"{Classes}\Directory\Background\shell\Osmium", "Compress this folder with Osmium", cmd("--shell compress-dialog \"%V.\""), exe);

            // Without the association, .osa files still get a menu.
            var archiveMenus = features.HasFlag(ShellFeatures.Association) ? menus : [.. menus, ".osa"];
            foreach (var ext in archiveMenus)
            {
                string root = MenuKey(ext);
                v.Add(new(root, "MUIVerb", "Osmium"));
                v.Add(new(root, "SubCommands", ""));
                v.Add(new(root, "Icon", $"{q(exe)},0"));
                v.Add(new(root, "MultiSelectModel", "Player"));
                AddVerb(v, $@"{root}\shell\10open", "Open in Osmium", cmd("--shell open \"%1\""), exe);
                AddVerb(v, $@"{root}\shell\20extracthere", "Extract here", cmd("--shell extract-here \"%1\""), exe);
                AddVerb(v, $@"{root}\shell\30extractto", "Extract to folder", cmd("--shell extract-to \"%1\""), exe);
                AddVerb(v, $@"{root}\shell\40test", "Test archive", cmd("--shell test \"%1\""), exe);
                AddVerb(v, $@"{root}\shell\50add", "Add to archive…", cmd("--shell compress-dialog \"%1\""), exe);
            }
        }
        if (features.HasFlag(ShellFeatures.Startup))
            v.Add(new(RunKey, RunValue, cmd("--tray")));
        return v;
    }

    /// <summary>At most five quick-compress profiles, each a known profile name in lower case; a hand-edited name that
    /// is not one (or has no letters) is skipped, so machine scope only ever writes known names.</summary>
    public static IReadOnlyList<string> KnownProfiles(IEnumerable<string> names)
    {
        var known = Profile.All.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Select(n => new string((n ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant())
            .Where(known.Contains).Distinct().Take(5).ToList();
    }

    private static void AddVerb(List<RegistryValue> v, string key, string text, string command, string exe)
    {
        v.Add(new(key, "MUIVerb", text));
        v.Add(new(key, "MultiSelectModel", "Player"));
        v.Add(new(key, "Icon", $"\"{exe}\",0"));
        v.Add(new($@"{key}\command", null, command));
    }
}

/// <summary>Which paths Osmium takes from its command line and from other instances.</summary>
public static class ShellPaths
{
    /// <summary>
    /// The full path for <paramref name="raw"/>, or null for a path Osmium refuses: a device or volume path ("\\?\",
    /// "\\.\", in any mix of separators that Windows makes into one), a ':' after the drive (an alternate data stream
    /// on Windows), or anything that is not a path. Explorer's "%V." on a drive root ("C:\." or the quoting accident
    /// "C:\"") gives the drive root.
    /// </summary>
    public static string? Accept(string raw)
    {
        string a = raw.Trim().TrimEnd('"');
        if (a.Length == 0) return null;
        if (a.StartsWith(@"\\?\", StringComparison.Ordinal) || a.StartsWith(@"\\.\", StringComparison.Ordinal)
            || a.StartsWith("//?/", StringComparison.Ordinal) || a.StartsWith("//./", StringComparison.Ordinal)) return null;
        if (OperatingSystem.IsWindows() && a.IndexOf(':', 2) >= 0) return null;
        if (a.Length == 2 && a[1] == ':') a += Path.DirectorySeparatorChar;
        try
        {
            string full = Path.GetFullPath(a);
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)) return null;
            return full.EndsWith(Path.DirectorySeparatorChar + ".", StringComparison.Ordinal) ? full[..^1] : full;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }
}

/// <summary>Parses the app's own command line (shell verbs, tray mode, registration, self-test).</summary>
public sealed record AppCommand(string Kind, string? Verb = null, string? Profile = null, string[]? Paths = null, string? Scope = null, ShellFeatures Features = ShellFeatures.None, string? Arg = null)
{
    public static AppCommand Parse(string[] args)
    {
        if (args.Length == 0) return new("show");
        switch (args[0].ToLowerInvariant())
        {
            case "--tray": return new("tray");
            case "--quit": return new("quit");
            case "--selftest-ui": return new("selftest", Arg: args.Length > 1 ? args[1] : "selftest", Paths: args.Length > 2 ? args[2..] : null);
            case "--register":
            case "--unregister":
            {
                string scope = "user";
                var feats = ShellFeatures.None;
                for (int i = 1; i < args.Length; i++)
                {
                    if (args[i] == "--scope" && i + 1 < args.Length) scope = args[++i];
                    else if (args[i] == "--features" && i + 1 < args.Length)
                        foreach (var f in args[++i].Split(','))
                            feats |= f.Trim().ToLowerInvariant() switch
                            {
                                "contextmenu" => ShellFeatures.ContextMenu, "assoc" => ShellFeatures.Association,
                                "startup" => ShellFeatures.Startup, "all" => ShellFeatures.All, _ => ShellFeatures.None,
                            };
                    else if (args[i] == "--all") feats = ShellFeatures.All;
                }
                // Without --features (or --all) nothing is registered: never the whole set by accident.
                return new(args[0].TrimStart('-').ToLowerInvariant(), Scope: scope, Features: feats);
            }
            case "--shell":
            {
                string verb = args.Length > 1 ? args[1] : "open";
                string? profile = null;
                var paths = new List<string>();
                for (int i = 2; i < args.Length; i++)
                {
                    if (args[i] == "--profile" && i + 1 < args.Length) profile = args[++i];
                    else if (ShellPaths.Accept(args[i]) is { } path) paths.Add(path);
                }
                return new("invoke", verb, profile, [.. paths]);
            }
            default:
                // Files passed directly (drag onto exe, "Open with"): archives open, anything else goes to Compress.
                var all = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).Select(ShellPaths.Accept).OfType<string>().ToArray();
                if (all.Length == 0) return new("show");
                return all.All(a => ArchiveSources.Extensions.Any(e => a.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                    ? new("invoke", "open", null, all)
                    : new("invoke", "compress-dialog", null, all);
        }
    }
}
