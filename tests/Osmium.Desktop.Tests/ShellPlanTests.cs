using Osmium.Core.Archives;
using Osmium.Desktop.Shell;

namespace Osmium.Desktop.Tests;

/// <summary>The Explorer integration as data: one Osmium menu per file, nothing written over other programs' keys,
/// and every key under something the uninstaller removes.</summary>
public class ShellPlanTests
{
    private const string Exe = @"C:\Program Files\Osmium & Co\Osmium%1 日本\Osmium.App.exe";
    private static List<RegistryValue> Plan(ShellFeatures f = ShellFeatures.All, params string[] quick) =>
        ShellRegistrationPlan.Build(Exe, @"C:\Program Files\Osmium\archive.ico", f, quick.Length == 0 ? ["balanced", "ultra"] : quick, ArchiveSources.Extensions);

    private static readonly string[] Archives = [".zip", ".7z", ".tar", ".gz", ".tgz", ".tbz", ".tbz2", ".bz2", ".xz", ".txz", ".zst", ".tzst"];

    [Fact]
    public void AnAllUsersRegistrationWritesNoRunValue()
    {
        Assert.Equal(ShellFeatures.ContextMenu | ShellFeatures.Association, ShellRegistrationPlan.ForScope("machine", ShellFeatures.All));
        Assert.DoesNotContain(Plan(ShellRegistrationPlan.ForScope("machine", ShellFeatures.All)), v => v.Key == ShellRegistrationPlan.RunKey);
        // The user's own registration keeps Start with Windows.
        Assert.Equal(ShellFeatures.All, ShellRegistrationPlan.ForScope("user", ShellFeatures.All));
        Assert.Contains(Plan(ShellRegistrationPlan.ForScope("user", ShellFeatures.Startup)), v => v.Key == ShellRegistrationPlan.RunKey);
    }

    [Fact]
    public void EachArchiveTypeHasExactlyOneMenuWithTheFiveVerbs()
    {
        var plan = Plan();
        Assert.Equal(Archives.Order(), ShellRegistrationPlan.MenuExtensions(ArchiveSources.Extensions).Order());
        foreach (var ext in Archives)
        {
            string root = ShellRegistrationPlan.MenuKey(ext);
            Assert.Contains(plan, v => v.Key == root && v.Name == "MUIVerb" && v.Value == "Osmium");
            var verbs = plan.Where(v => v.Key.StartsWith(root + @"\shell\", StringComparison.Ordinal) && v.Name == "MUIVerb").Select(v => v.Value).ToList();
            Assert.Equal(["Open in Osmium", "Extract here", "Extract to folder", "Test archive", "Add to archive…"], verbs);
        }
        Assert.DoesNotContain(plan, v => v.Key.Contains(@"\.tar.gz\", StringComparison.Ordinal) || v.Key.Contains(@"SystemFileAssociations\.osa", StringComparison.Ordinal));
        string appliesTo = plan.Single(v => v.Name == "AppliesTo").Value;
        foreach (var ext in Archives.Append(".osa")) Assert.Contains("NOT System.FileExtension:=" + ext, appliesTo, StringComparison.Ordinal);
    }

    [Fact]
    public void FilesAndFoldersGetCompressToZipWithoutRenumberingTheQuickVerbs()
    {
        var plan = Plan();
        foreach (var root in new[] { @"Software\Classes\*\shell\Osmium", @"Software\Classes\Directory\shell\Osmium" })
        {
            Assert.Contains(plan, v => v.Key == root + @"\shell\30zip" && v.Name == "MUIVerb" && v.Value == "Compress to ZIP");
            Assert.Contains(plan, v => v.Key == root + @"\shell\30zip\command" && v.Value.EndsWith("--shell zip \"%1\"", StringComparison.Ordinal));
            Assert.Contains(plan, v => v.Key == root + @"\shell\20quickbalanced\command");
            Assert.Contains(plan, v => v.Key == root + @"\shell\21quickultra\command");
        }
    }

    [Fact]
    public void NothingIsWrittenOverAnotherProgramsChoice()
    {
        foreach (var v in Plan())
        {
            Assert.DoesNotContain(@"\FileExts", v.Key, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("UserChoice", v.Key, StringComparison.OrdinalIgnoreCase);
            foreach (var ext in Archives)
            {
                Assert.NotEqual(@"Software\Classes\" + ext, v.Key, StringComparer.OrdinalIgnoreCase);
                Assert.False(v.Key.StartsWith(@"Software\Classes\" + ext + @"\", StringComparison.OrdinalIgnoreCase), v.Key);
            }
        }
    }

    [Fact]
    public void EveryKeyIsOwnedEveryVerbIsPlayerAndCommandsQuoteThePath()
    {
        var plan = Plan();
        foreach (var v in plan.Where(v => v.Key != ShellRegistrationPlan.RunKey && v.Key != @"Software\Classes\.osa"))
            Assert.Contains(ShellRegistrationPlan.OwnedKeys, k => v.Key.StartsWith(k, StringComparison.OrdinalIgnoreCase));
        foreach (var cmd in plan.Where(v => v.Key.EndsWith(@"\command", StringComparison.Ordinal)))
        {
            Assert.Contains(plan, v => v.Key == cmd.Key[..^@"\command".Length] && v.Name == "MultiSelectModel" && v.Value == "Player");
            Assert.StartsWith($"\"{Exe}\" ", cmd.Value, StringComparison.Ordinal);
        }
        foreach (var ext in Archives) Assert.Contains(ext, ShellRegistrationPlan.ArchiveExtensionsEverRegistered);
    }

    [Fact]
    public void WithoutTheAssociationOsaFilesStillGetAMenu()
    {
        var plan = Plan(ShellFeatures.ContextMenu);
        Assert.Contains(plan, v => v.Key == ShellRegistrationPlan.MenuKey(".osa") && v.Name == "MUIVerb");
        Assert.DoesNotContain(plan, v => v.Key == @"Software\Classes\.osa");
    }

    [Fact]
    public void QuickProfilesAreKnownNamesOnly()
    {
        Assert.Equal(["balanced"], ShellRegistrationPlan.KnownProfiles(["Balanced", "!!!", "evil profile", "balanced", ""]));
        var plan = Plan(ShellFeatures.ContextMenu, "!!!", "max");
        Assert.Contains(plan, v => v.Key.EndsWith(@"\20quickmax", StringComparison.Ordinal) && v.Name == "MUIVerb");
    }

    [Fact]
    public void TheBackgroundVerbWorksOnADriveRoot()
    {
        Assert.Contains(Plan(), v => v.Key == @"Software\Classes\Directory\Background\shell\Osmium\command" && v.Value.EndsWith("\"%V.\"", StringComparison.Ordinal));
    }
}

/// <summary>Files passed to Osmium directly, and the paths it accepts.</summary>
public class AppCommandArchiveTests
{
    private static string P(params string[] s) => Path.GetFullPath(Path.Combine([Path.GetTempPath(), .. s]));

    [Fact]
    public void ArchivesOfEveryTypeOpenAndAnythingElseGoesToCompress()
    {
        Assert.Equal("open", AppCommand.Parse([P("a.zip"), P("b.7z"), P("c.tar.gz")]).Verb);
        Assert.Equal("compress-dialog", AppCommand.Parse([P("a.zip"), P("notes.txt")]).Verb);
        var zip = AppCommand.Parse(["--shell", "zip", P("x.txt")]);
        Assert.Equal(("invoke", "zip"), (zip.Kind, zip.Verb));
    }

    [Fact]
    public void RegisteringWithoutFeaturesRegistersNothing()
    {
        Assert.Equal(ShellFeatures.None, AppCommand.Parse(["--register"]).Features);
        Assert.Equal(ShellFeatures.None, AppCommand.Parse(["--unregister", "--scope", "machine"]).Features);
        Assert.Equal(ShellFeatures.All, AppCommand.Parse(["--register", "--all"]).Features);
    }

    [Fact]
    public void DevicePathsAreRefused()
    {
        Assert.Null(ShellPaths.Accept(@"\\?\GLOBALROOT\Device\Harddisk0"));
        Assert.Null(ShellPaths.Accept(@"\\.\pipe\x"));
        Assert.Null(ShellPaths.Accept(""));
        Assert.Empty(AppCommand.Parse(["--shell", "compress-quick", @"\\.\PhysicalDrive0"]).Paths!);
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(ShellPaths.Accept(@"C:\a.txt:secret"));
            Assert.Equal(@"C:\", ShellPaths.Accept("C:\""));
            Assert.Equal(@"C:\", ShellPaths.Accept(@"C:\."));
        }
    }

    [Fact]
    public void DevicePathsWithMixedSeparatorsAreRefused()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Only Windows reads these spellings as device paths.");
        foreach (var raw in new[] { @"\/.\PhysicalDrive0", @"\/?\GLOBALROOT\Device\Harddisk0", @"/\.\pipe\x", @"/\?/C:\x", @"\\.//PhysicalDrive0" })
            Assert.Null(ShellPaths.Accept(raw));
    }
}
