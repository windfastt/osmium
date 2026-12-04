using Osmium.Desktop.Settings;
using Osmium.Testing;

namespace Osmium.Tray.Tests;

/// <summary>The start-up log line for a settings file that could not be used says what actually happened.</summary>
public class SettingsProblemTests
{
    [Fact]
    public void ASettingsFileThatLoadsLogsNothing()
    {
        string root = TestFolder.Create("osmium-settings-");
        try
        {
            var store = new SettingsStore(Path.Combine(root, "settings.json"));
            store.Load();
            Assert.Null(Program.SettingsProblem(store));
        }
        finally { TestFolder.Delete(root); }
    }

    [Fact]
    public void ADamagedFileLogsTheStoresOwnWordsAndTheCopyItKept()
    {
        string root = TestFolder.Create("osmium-settings-");
        try
        {
            string file = Path.Combine(root, "settings.json");
            File.WriteAllText(file, "{ \"general\": ");
            var store = new SettingsStore(file);
            store.Load();
            string line = Assert.IsType<string>(Program.SettingsProblem(store));
            Assert.Equal("settings: " + store.LastError, line);
            Assert.Contains("is damaged", line, StringComparison.Ordinal);
            Assert.Contains("A copy was kept as", line, StringComparison.Ordinal);
            Assert.DoesNotContain("reset", line, StringComparison.Ordinal);
            Assert.DoesNotContain("a backup was kept", line, StringComparison.Ordinal);
        }
        finally { TestFolder.Delete(root); }
    }

    [Fact]
    public void TheTraysMainThreadIsSingleThreaded()
    {
        // The shell, the clipboard and the notification-area calls need a single-threaded apartment on the main thread.
        var main = typeof(Program).GetMethod("Main", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.NotNull(main.GetCustomAttributes(typeof(STAThreadAttribute), inherit: false).SingleOrDefault());
    }
}
