using System.Text.Json.Nodes;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Tests;

/// <summary>settings.json is never lost, never stops the start, and keeps what a newer version wrote.</summary>
[Collection(nameof(SettingsStoreTests))]
[CollectionDefinition(nameof(SettingsStoreTests), DisableParallelization = true)]
public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(AppContext.BaseDirectory, "settings-work", Guid.NewGuid().ToString("N"));
    private string File1 => Path.Combine(_dir, "settings.json");

    public SettingsStoreTests()
    {
        Directory.CreateDirectory(_dir);
        SettingsStore.ReadTries = 2;
        SettingsStore.ReadPause = TimeSpan.FromMilliseconds(5);
    }

    public void Dispose()
    {
        SettingsStore.ReadTries = 3;
        SettingsStore.ReadPause = TimeSpan.FromMilliseconds(150);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private OsmiumSettings LoadText(string json, out SettingsStore store)
    {
        File.WriteAllText(File1, json);
        store = new SettingsStore(File1);
        return store.Load();
    }

    public static TheoryData<string> Sections => new()
    {
        "general", "compression", "codecs", "filters", "analysis", "performance", "security", "integration", "watch", "cluster", "experimental",
    };

    [Theory]
    [MemberData(nameof(Sections))]
    public void ANullSectionTakesItsDefaults(string section)
    {
        var s = LoadText($$"""{ "{{section}}": null, "compression": { "profile": "Max" } }""".Replace("\"compression\": { \"profile\": \"Max\" }", section == "compression" ? "\"x\": 1" : "\"compression\": { \"profile\": \"Max\" }"), out var store);
        Assert.Null(store.LastError);
        Assert.NotNull(s.General);
        Assert.NotNull(s.Watch.Folders);
        Assert.NotNull(s.Cluster.Workers);
        Assert.NotNull(s.Integration.QuickProfiles);
        if (section != "compression") Assert.Equal(ProfileName.Max, s.Compression.Profile);
        Assert.NotNull(s.Clone().Experimental);
    }

    [Fact]
    public void NullListsAndOutOfRangeNumbersAreRepaired()
    {
        var s = LoadText("""
            { "watch": { "enabled": true, "folders": [ null, { "path": null }, { "path": "C:\\in", "include": null, "settleSeconds": -5 } ] },
              "cluster": { "workers": null, "workerPort": 80 },
              "integration": { "quickProfiles": null },
              "performance": { "threads": 99999 } }
            """, out var store);
        Assert.Null(store.LastError);
        Assert.Single(s.Watch.Folders);
        Assert.Equal("*", s.Watch.Folders[0].Include);
        Assert.Equal(0, s.Watch.Folders[0].SettleSeconds);
        Assert.Empty(s.Cluster.Workers);
        Assert.Equal(1024, s.Cluster.WorkerPort);
        Assert.Equal(512, s.Performance.Threads);
        Assert.NotNull(s.Integration.QuickProfiles);
    }

    [Fact]
    public void AFileFromANewerVersionKeepsItsKeysAndUnknownValuesTakeTheDefaultWithAWarning()
    {
        var s = LoadText("""
            { "general": { "theme": "Sepia", "notifications": "FailuresOnly", "futureKey": 5 },
              "compression": { "profile": "Hyper" },
              "newSection": { "a": [1, 2] },
              "watch": { "folders": [ { "path": "D:\\w", "profile": "Hyper", "futureFolderKey": true } ] } }
            """, out var store);
        Assert.Null(store.LastError);
        Assert.Equal(ThemeMode.System, s.General.Theme);
        Assert.Equal(NotificationMode.FailuresOnly, s.General.Notifications);
        Assert.Equal(ProfileName.Balanced, s.Compression.Profile);
        Assert.Equal(ProfileName.Balanced, s.Watch.Folders[0].Profile);
        Assert.Equal(3, store.Warnings.Count);
        Assert.Contains(store.Warnings, w => w.StartsWith("Theme:", StringComparison.Ordinal));

        store.Save(s);
        var written = JsonNode.Parse(File.ReadAllText(File1))!;
        Assert.Equal(5, (int)written["general"]!["futureKey"]!);
        Assert.Equal(2, written["newSection"]!["a"]!.AsArray().Count);
        Assert.True((bool)written["watch"]!["folders"]![0]!["futureFolderKey"]!);
        Assert.Equal("FailuresOnly", (string)written["general"]!["notifications"]!);
    }

    [Theory]
    [InlineData(SpareCopySetting.Automatic)]
    [InlineData(SpareCopySetting.Always)]
    [InlineData(SpareCopySetting.Never)]
    public void TheSpareCopySettingIsSavedAndReadBack(SpareCopySetting value)
    {
        Assert.Equal(SpareCopySetting.Automatic, new OsmiumSettings().Compression.SpareCopies);
        var store = new SettingsStore(File1);
        var s = new OsmiumSettings();
        s.Compression.SpareCopies = value;
        store.Save(s);
        Assert.Equal(value.ToString(), (string)JsonNode.Parse(File.ReadAllText(File1))!["compression"]!["spareCopies"]!);
        var again = new SettingsStore(File1);
        Assert.Equal(value, again.Load().Compression.SpareCopies);
        Assert.Empty(again.Warnings);
    }

    [Fact]
    public void AnUnknownSpareCopyValueKeepsTheDefaultWithAWarning()
    {
        var s = LoadText("""{ "compression": { "spareCopies": "Sometimes", "profile": "Max" } }""", out var store);
        Assert.Null(store.LastError);
        Assert.Equal(SpareCopySetting.Automatic, s.Compression.SpareCopies);
        Assert.Equal(ProfileName.Max, s.Compression.Profile);
        Assert.Contains(store.Warnings, w => w.StartsWith("Spare copy of the file list:", StringComparison.Ordinal));
    }

    [Fact]
    public void OnlyInvalidJsonIsDamageAndEachCopyGetsItsOwnName()
    {
        LoadText("{ not json", out var store);
        Assert.Contains("A copy was kept as", store.LastError, StringComparison.Ordinal);
        new SettingsStore(File1).Load();
        var copies = Directory.GetFiles(_dir, "settings.json.bad-*");
        Assert.Equal(2, copies.Length);
        Assert.All(copies, c => Assert.Equal("{ not json", File.ReadAllText(c)));
    }

    [Fact]
    public void AnUnreadableFileIsNeverSavedOverUntilItCanBeRead()
    {
        var good = new OsmiumSettings();
        good.Compression.Profile = ProfileName.Ultra;
        new SettingsStore(File1).Save(good);
        string before = File.ReadAllText(File1);
        var store = new SettingsStore(File1);
        using (new FileStream(File1, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var s = store.Load();
            Assert.True(store.Unreadable);
            Assert.Contains("could not be read", store.LastError, StringComparison.Ordinal);
            Assert.DoesNotContain("copy", store.LastError, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(ProfileName.Balanced, s.Compression.Profile);
            Assert.Throws<IOException>(() => store.Save(s));
        }
        Assert.Equal(before, File.ReadAllText(File1));
        Assert.Empty(Directory.GetFiles(_dir, "settings.json.bad-*"));
        Assert.Equal(ProfileName.Ultra, store.Load().Compression.Profile);
        Assert.False(store.Unreadable);
    }

    [Fact]
    public void ASaveIsRefusedWhileTheFileHasNotBeenReadEvenOnceTheLockIsGone()
    {
        var good = new OsmiumSettings();
        good.Compression.Profile = ProfileName.Ultra;
        new SettingsStore(File1).Save(good);
        string before = File.ReadAllText(File1);
        var store = new SettingsStore(File1);
        OsmiumSettings defaults;
        using (new FileStream(File1, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            defaults = store.Load();
        Assert.True(store.Unreadable);
        defaults.General.OpenFolderWhenDone = true;
        // The defaults in memory are not the user's settings: they never replace the file, readable or not.
        Assert.Throws<IOException>(() => store.Save(defaults));
        Assert.Equal(before, File.ReadAllText(File1));
        Assert.True(store.Unreadable);
        Assert.Equal(ProfileName.Ultra, store.Load().Compression.Profile);
        Assert.False(store.Unreadable);
    }

    [Fact]
    public void AValueOfTheWrongTypeTakesItsDefaultAndKeepsEverythingElse()
    {
        var s = LoadText("""
            { "compression": { "profile": "Ultra" },
              "performance": { "threads": "many", "keepAwake": false },
              "general": { "openFolderWhenDone": 5, "theme": "Dark" },
              "cluster": { "workerPort": 99999999999 },
              "watch": 7,
              "futureSection": { "a": 1 } }
            """, out var store);
        Assert.Null(store.LastError);
        Assert.Empty(Directory.GetFiles(_dir, "settings.json.bad-*"));
        Assert.Equal(ProfileName.Ultra, s.Compression.Profile);
        Assert.False(s.Performance.KeepAwake);
        Assert.Equal(new PerformanceSettings().Threads, s.Performance.Threads);
        Assert.Equal(ThemeMode.Dark, s.General.Theme);
        Assert.False(s.General.OpenFolderWhenDone);
        Assert.Equal(new ClusterSettings().WorkerPort, s.Cluster.WorkerPort);
        Assert.NotNull(s.Watch.Folders);
        foreach (var name in new[] { "performance.threads", "general.openFolderWhenDone", "cluster.workerPort", "watch" })
            Assert.Contains(store.Warnings, w => w.StartsWith(name + ":", StringComparison.Ordinal));
        store.Save(s);
        Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(File1))!["futureSection"]!["a"]!);
    }

    [Fact]
    public void JsonThatHoldsNoSettingsIsDamage()
    {
        LoadText("[1, 2]", out var store);
        Assert.Contains("A copy was kept as", store.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void TheThemeAppliesWithoutARestart()
    {
        var theme = SettingReflector.Describe(new OsmiumSettings()).Single(d => d.Key == "General.Theme");
        Assert.False(theme.RequiresRestart);
    }
}
