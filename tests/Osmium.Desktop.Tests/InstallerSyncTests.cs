using Osmium.Desktop.Shell;

namespace Osmium.Desktop.Tests;

/// <summary>The installer removes every key the app can write, for every extension any version registered.</summary>
public class InstallerSyncTests
{
    private static string Script()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Osmium.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir.FullName, "installer", "osmium.iss"));
    }

    [Fact]
    public void UninstallRemovesEveryOwnedKey()
    {
        string iss = Script();
        foreach (var key in ShellRegistrationPlan.OwnedKeys)
        {
            bool whole = iss.Contains($"RegDeleteKeyIncludingSubkeys(HKA, '{key}');", StringComparison.Ordinal);
            // .osa's open-with list may hold other programs: only Osmium's value goes.
            bool value = key.EndsWith(@"\OpenWithProgids", StringComparison.Ordinal)
                && iss.Contains($"RegDeleteValue(HKA, '{key}', '{ShellRegistrationPlan.ProgId}');", StringComparison.Ordinal);
            Assert.True(whole || value, "the uninstaller does not remove " + key);
        }
        foreach (var ext in ShellRegistrationPlan.ArchiveExtensionsEverRegistered)
            Assert.Contains($@"SystemFileAssociations\{ext}\shell\Osmium", iss, StringComparison.Ordinal);
    }

    [Fact]
    public void SendToOffersZipAndTheTaskNamesArchives()
    {
        string iss = Script();
        Assert.Contains("Osmium (ZIP)\"; Filename: \"{app}\\{#AppExe}\"; Parameters: \"--shell zip\"", iss, StringComparison.Ordinal);
        Assert.Contains("Add Osmium to the Explorer menu of files, folders and archives", iss, StringComparison.Ordinal);
        Assert.Contains("any kept copies of files you changed after opening them from an archive?", iss, StringComparison.Ordinal);
    }
}
