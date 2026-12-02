using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Tests.Serialization;

/// <summary>The self-test's isolated data folder: off by default, and when set, every data path is below it.</summary>
[Collection(nameof(AppPathsOverrideTests))]
[CollectionDefinition(nameof(AppPathsOverrideTests), DisableParallelization = true)]
public class AppPathsOverrideTests
{
    private static string[] All() => [AppPaths.Roaming, AppPaths.Local, AppPaths.SettingsFile, AppPaths.RulesFile, AppPaths.HistoryFile, AppPaths.LogDir];

    [Fact]
    public void WithoutAnOverrideEveryPathIsWhatItWas()
    {
        Assert.Null(AppPaths.Override);
        string roaming = AppPaths.Portable ? Path.Combine(AppContext.BaseDirectory, "data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Osmium");
        string local = AppPaths.Portable ? Path.Combine(AppContext.BaseDirectory, "data", "local")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Osmium");
        Assert.Equal(
            [roaming, local, Path.Combine(roaming, "settings.json"), Path.Combine(roaming, "rules.json"), Path.Combine(local, "history.json"),
                Path.Combine(local, "logs")],
            All());
    }

    [Fact]
    public void WithAnOverrideEveryPathIsBelowIt()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "osmium-isolated-" + Guid.NewGuid().ToString("N")));
        try
        {
            AppPaths.Override = root;
            foreach (var p in All())
                Assert.StartsWith(root + Path.DirectorySeparatorChar, Path.GetFullPath(p), StringComparison.Ordinal);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "Roaming", "settings.json")), Path.GetFullPath(AppPaths.SettingsFile));
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "Local", "history.json")), Path.GetFullPath(AppPaths.HistoryFile));
            Assert.Equal(6, All().Distinct(StringComparer.Ordinal).Count());
        }
        finally { AppPaths.Override = null; }
    }
}
