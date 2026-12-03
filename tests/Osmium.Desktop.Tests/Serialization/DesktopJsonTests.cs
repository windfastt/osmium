using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Osmium.Core.Planning;
using Osmium.Desktop.Ipc;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Serialization;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Tests.Serialization;

/// <summary>
/// Desktop's compile-time JSON metadata writes exactly the bytes the reflection-based serializer wrote with the same
/// options, and reads what it read: settings.json, history.json and the pipe messages.
/// </summary>
public class DesktopJsonTests
{
    /// <summary>The options settings.json was read and written with before the generated metadata, resolved by reflection.</summary>
    private static readonly JsonSerializerOptions ReflectionSettings = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private static readonly JsonSerializerOptions ReflectionDefaults = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private static readonly JsonSerializerOptions ReflectionWeb = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private static string Lines(string text) => text.ReplaceLineEndings(Environment.NewLine);

    private static string Temp(string name) => Path.Combine(Path.GetTempPath(), $"osmium-{name}-{Guid.NewGuid():N}.json");

    // ------------------------------------------------------------------ settings.json

    /// <summary>A settings document as Osmium 0.1.1 wrote it and people edit it.</summary>
    private const string Settings011 = """
        {
          // written by Osmium 0.1.1, then edited by hand
          "schemaVersion": 1,
          "general": { "theme": "Dark", "notifications": "failuresOnly", "closeButton": 1, "output": "Folder",
            "outputFolder": "D:\\Archives\\Ünïcødé <&> 'q' \"dq\" \t tab", "startWithWindows": false },
          "compression": { "profile": "Ultra", "dedup": "Chunks", "excludes": [], "blockSizeMiB": 64, "decodeSpeedWeight": "Strong" },
          "codecs": { "cmMemoryBits": 26, "allowCm": false },
          "performance": { "threads": 2, "priority": 0, "memoryLimitMiB": 2147483647 },
          "security": { "kdfIterations": 600000, "encryptByDefault": true },
          "integration": { "quickProfiles": [], "coalesceMs": 0 },
          "watch": { "enabled": true, "folders": [ { "path": "C:\\In\\日本語", "minSize": 9007199254740993, "profile": "Max", "settleSeconds": -1 } ] },
          "cluster": { "workers": ["10.0.0.2:46510", "host\u0001name"], "workerPort": 46511, "clusterKey": "" },
          "experimental": { "enabled": true, "hugeTables": true },
          "futureThing": { "a": [1, 2.5, null, -0.0, 1e300], "b": "\u0001\u2028<>&", "c": {} },
          "zFuture": 1.0e3,
        }
        """;

    [Fact]
    public void TheSettingsDocumentOf011LoadsAndWritesBackAsBefore()
    {
        string path = Temp("settings"), back = Temp("settings-back");
        try
        {
            File.WriteAllText(path, Settings011);
            var store = new SettingsStore(path);
            var s = store.Load();
            Assert.Null(store.LastError);
            Assert.Equal(ThemeMode.Dark, s.General.Theme);
            Assert.Equal(NotificationMode.FailuresOnly, s.General.Notifications);
            Assert.Equal(CloseAction.Exit, s.General.CloseButton);
            Assert.Equal(PriorityLevel.Idle, s.Performance.Priority);
            Assert.Equal(ProfileName.Max, s.Watch.Folders.Single().Profile);
            Assert.Equal(9007199254740993, s.Watch.Folders.Single().MinSize);
            Assert.Equal(["futureThing", "zFuture"], s.Extra!.Keys.Order(StringComparer.Ordinal));
            new SettingsStore(back).Save(s);

            var before = JsonSerializer.Deserialize<OsmiumSettings>(Settings011, ReflectionSettings)!;
            SettingsNormalizer.Normalize(before); // out-of-range numbers are clamped on load
            Assert.Equal(JsonSerializer.Serialize(before, ReflectionSettings), File.ReadAllText(back));
            Assert.Contains("\"zFuture\": 1.0e3", File.ReadAllText(back), StringComparison.Ordinal);
            Assert.Contains("\"outputFolder\": \"D:\\\\Archives\\\\\\u00DCn\\u00EFc\\u00F8d\\u00E9 \\u003C\\u0026\\u003E \\u0027q\\u0027 \\u0022dq\\u0022 \\t tab\"",
                File.ReadAllText(back), StringComparison.Ordinal);
        }
        finally { File.Delete(path); File.Delete(back); }
    }

    public static TheoryData<string> SettingsSamples() => new()
    {
        Settings011,
        "{}",
        """{ "general": { "theme": 2, "notifications": "NONE" }, "compression": { "profile": "insane" }, "security": { "protection": "compatible" } }""",
        """{ "schemaVersion": 99, "compression": { "excludes": ["\u0000", "<>&'+", "é"], "blockSizeMiB": -1 }, "watch": { "folders": [] }, "x": null }""",
        """{ "performance": { "threads": 2147483647, "memoryLimitMiB": -2147483648 }, "watch": { "folders": [ { "minSize": 9223372036854775807 }, { "minSize": -9223372036854775808, "include": "" } ] } }""",
    };

    [Theory]
    [MemberData(nameof(SettingsSamples))]
    public void SettingsAreWrittenAndReadAsByReflection(string json)
    {
        var generated = JsonSerializer.Deserialize(json, DesktopSettingsJson.Default.OsmiumSettings)!;
        var reflected = JsonSerializer.Deserialize<OsmiumSettings>(json, ReflectionSettings)!;
        string a = JsonSerializer.Serialize(generated, DesktopSettingsJson.Default.OsmiumSettings);
        Assert.Equal(JsonSerializer.Serialize(reflected, ReflectionSettings), a);
        Assert.Equal(JsonSerializer.Serialize(generated, ReflectionSettings), a);
        // A clone is repaired as a load is.
        SettingsNormalizer.Normalize(reflected);
        Assert.Equal(JsonSerializer.Serialize(reflected, ReflectionSettings), JsonSerializer.Serialize(generated.Clone(), SettingsStore.Json));
    }

    [Fact]
    public void EveryEnumValueOfEverySettingIsWrittenAsByReflection()
    {
        int checkedValues = 0;
        foreach (var d in SettingReflector.Describe(new OsmiumSettings()).Where(d => d.ValueType.IsEnum))
            foreach (var name in Enum.GetNames(d.ValueType))
            {
                var s = new OsmiumSettings();
                SettingReflector.Describe(s).Single(x => x.Key == d.Key).Set(name);
                string generated = JsonSerializer.Serialize(s, DesktopSettingsJson.Default.OsmiumSettings);
                Assert.Equal(JsonSerializer.Serialize(s, ReflectionSettings), generated);
                Assert.Equal(generated, JsonSerializer.Serialize(JsonSerializer.Deserialize(generated, DesktopSettingsJson.Default.OsmiumSettings), DesktopSettingsJson.Default.OsmiumSettings));
                checkedValues++;
            }
        var folder = new WatchFolderConfig();
        foreach (var p in Enum.GetValues<ProfileName>())
        {
            var s = new OsmiumSettings();
            s.Watch.Folders.Add(new WatchFolderConfig { Profile = p, Path = folder.Path });
            Assert.Equal(JsonSerializer.Serialize(s, ReflectionSettings), JsonSerializer.Serialize(s, DesktopSettingsJson.Default.OsmiumSettings));
        }
        Assert.True(checkedValues > 20, $"only {checkedValues} enum values checked");
    }

    [Theory]
    [InlineData("""{ "general": { "theme": "Purple" } }""", "Theme")]
    [InlineData("""{ "compression": { "profile": "" } }""", "Default profile")]
    [InlineData("""{ "general": { "theme": null } }""", "Theme")]
    [InlineData("""{ "performance": { "priority": 99 } }""", "Process priority")]
    [InlineData("""{ "performance": { "priority": -1.5 } }""", "Process priority")]
    public void AnEnumValueThisVersionDoesNotKnowTakesTheDefaultAndIsReported(string json, string label)
    {
        string path = Temp("settings-newer");
        try
        {
            File.WriteAllText(path, json);
            var store = new SettingsStore(path);
            Assert.Equal(JsonSerializer.Serialize(new OsmiumSettings(), ReflectionSettings), JsonSerializer.Serialize(store.Load(), SettingsStore.Json));
            Assert.Null(store.LastError);
            Assert.StartsWith(label + ":", Assert.Single(store.Warnings), StringComparison.Ordinal);
        }
        finally
        {
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*")) File.Delete(f);
        }
    }

    [Fact]
    public void AnEnumWrittenAsSomethingElseIsStillDamage()
    {
        const string json = """{ "general": { "theme": true } }""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, DesktopSettingsJson.Default.OsmiumSettings));
    }

    [Theory]
    [InlineData("""{ "performance": { "priority": "Normal, Idle" } }""", PriorityLevel.Normal)]
    [InlineData("""{ "performance": { "priority": " belownormal " } }""", PriorityLevel.BelowNormal)]
    [InlineData("""{ "performance": { "priority": "2" } }""", PriorityLevel.Normal)]
    [InlineData("""{ "performance": { "priority": "idle" } }""", PriorityLevel.Idle)]
    public void OddButKnownEnumValuesAreReadAsBefore(string json, PriorityLevel expected)
    {
        Assert.Equal(expected, JsonSerializer.Deserialize<OsmiumSettings>(json, ReflectionSettings)!.Performance.Priority);
        Assert.Equal(expected, JsonSerializer.Deserialize(json, DesktopSettingsJson.Default.OsmiumSettings)!.Performance.Priority);
    }

    // ------------------------------------------------------------------ history.json

    /// <summary>A history document as Osmium 0.1.1 wrote it (no Recycle member).</summary>
    private const string History011 = """
        [{"Name":"Report \u00FC\u0001 <&>.osa","Kind":0,"State":3,"In":9007199254740993,"Out":12345,"Output":"C:\\Out\\Report.osa","Created":"2026-03-04T05:06:07.1234567+01:00","Seconds":1.5,"Error":null},{"Name":"b","Kind":1,"State":4,"In":0,"Out":0,"Output":null,"Created":"2026-03-04T05:06:07Z","Seconds":0.1,"Error":"Wrong password \"x\"\n日本"},{"Name":"c","Kind":2,"State":5,"In":-1,"Out":0,"Output":"","Created":"0001-01-01T00:00:00","Seconds":1E-07,"Error":null}]
        """;

    /// <summary>A history document as Osmium writes it today.</summary>
    private const string HistoryNow = """
        [{"Name":"r","Kind":0,"State":3,"In":1,"Out":2,"Output":"o","Created":"2026-11-30T10:00:00.5Z","Seconds":123456.789,"Error":null,"Recycle":{"Moved":3,"Kept":1,"Gone":0,"Others":2}},{"Name":"s","Kind":0,"State":4,"In":1,"Out":2,"Output":null,"Created":"2026-11-30T10:00:00","Seconds":0,"Error":null,"Recycle":null}]
        """;

    /// <summary>What the job list wrote back for <see cref="HistoryNow"/> before the generated metadata (recorded; a
    /// loaded job's clock starts at zero).</summary>
    private const string HistoryNowWritten = """
        [{"Name":"r","Kind":0,"State":3,"In":1,"Out":2,"Output":"o","Created":"2026-11-30T10:00:00.5Z","Seconds":0,"Error":null,"Recycle":{"Moved":3,"Kept":1,"Gone":0,"Others":2}},{"Name":"s","Kind":0,"State":4,"In":1,"Out":2,"Output":null,"Created":"2026-11-30T10:00:00","Seconds":0,"Error":null,"Recycle":null}]
        """;

    [Theory]
    [InlineData(History011)]
    [InlineData(HistoryNow)]
    [InlineData("[]")]
    public void HistoryIsWrittenAndReadAsByReflection(string json)
    {
        var generated = JsonSerializer.Deserialize(json, DesktopJson.Default.ListHistoryEntry)!;
        var reflected = JsonSerializer.Deserialize<List<JobManager.HistoryEntry>>(json, ReflectionDefaults)!;
        Assert.Equal(reflected, generated);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(reflected, ReflectionDefaults), JsonSerializer.SerializeToUtf8Bytes(generated, DesktopJson.Default.ListHistoryEntry));
    }

    [Fact]
    public void HistoryBuiltInCodeIsWrittenAsByReflection()
    {
        List<JobManager.HistoryEntry> h =
        [
            new("<&> 'é' \u0000 日本 \uD83D\uDE00", JobKind.Compress, JobState.Completed, long.MaxValue, long.MinValue, null,
                new DateTime(2026, 12, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567), 0.1 + 0.2, null, new RecycleSummary(int.MaxValue, 0, -1, 2)),
            new("", JobKind.Extract, JobState.Failed, 0, 0, "", DateTime.MinValue, double.Epsilon, "error\r\n\t\"x\""),
            new("t", JobKind.Test, JobState.Canceled, 1, 1, "o", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Local), 1e300, ""),
            new("q", (JobKind)7, (JobState)(-1), -1, -1, null, DateTime.MaxValue, -0.0, null),
        ];
        foreach (var state in Enum.GetValues<JobState>())
            foreach (var kind in Enum.GetValues<JobKind>())
                h.Add(new("e", kind, state, 1, 2, null, DateTime.UnixEpoch, 1.5, null));
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(h, ReflectionDefaults), JsonSerializer.SerializeToUtf8Bytes(h, DesktopJson.Default.ListHistoryEntry));
    }

    [Fact]
    public void TheJobListWritesHistoryBackAsBefore()
    {
        string path = Temp("history");
        try
        {
            File.WriteAllText(path, HistoryNow);
            using (new JobManager(() => new OsmiumSettings(), () => new RuleSet(), path)) { }
            Assert.Equal(HistoryNowWritten, File.ReadAllText(path));

            File.WriteAllText(path, History011);
            using (var jm = new JobManager(() => new OsmiumSettings(), () => new RuleSet(), path))
                Assert.Equal(3, jm.Snapshot().Count);
            var back = JsonSerializer.Deserialize<List<JobManager.HistoryEntry>>(File.ReadAllText(path), ReflectionDefaults)!;
            Assert.Equal(["Report ü\u0001 <&>.osa", "b", "c"], back.Select(e => e.Name));
            Assert.All(back, e => Assert.Null(e.Recycle));
        }
        finally { File.Delete(path); }
    }

    // ------------------------------------------------------------------ pipe messages

    public static TheoryData<IpcMessage> Messages() => new()
    {
        new IpcMessage(),
        new IpcMessage { V = 2, Type = "invoke", Verb = "compress-dialog", Profile = "Ultra <&> 'é' \u0001 日本", Args = ["/a/b <&>.txt", @"C:\x\ü.txt"], Cwd = @"C:\", Page = "jobs" },
        new IpcMessage { V = int.MinValue, Type = "", Verb = null, Profile = null, Args = [], Cwd = null, Page = null },
    };

    [Theory]
    [MemberData(nameof(Messages))]
    public void PipeMessagesAreWrittenAsByReflection(IpcMessage m)
    {
        byte[] generated = JsonSerializer.SerializeToUtf8Bytes(m, DesktopIpcJson.Default.IpcMessage);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(m, ReflectionWeb), generated);
        var back = JsonSerializer.Deserialize(generated, DesktopIpcJson.Default.IpcMessage)!;
        Assert.Equal(m with { Args = back.Args }, back);
        Assert.Equal(m.Args, back.Args);
    }

    [Theory]
    [InlineData("""{"v":1,"type":"invoke","verb":"compress-dialog","profile":"Ultra <&> \u00FC\u0001 日本","args":[],"cwd":"C:\\","page":null}""",
        """{"v":1,"type":"invoke","verb":"compress-dialog","profile":"Ultra \u003C\u0026\u003E \u00FC\u0001 \u65E5\u672C","args":[],"cwd":"C:\\","page":null}""")]
    [InlineData("""{"V":"2","TYPE":"show","Page":"jobs","Args":[],"extra":{"x":1}}""",
        """{"v":2,"type":"show","verb":null,"profile":null,"args":[],"cwd":null,"page":"jobs"}""")]
    public async Task PipeMessagesAreReadAndWrittenAsBefore(string sent, string written)
    {
        var ct = TestContext.Current.CancellationToken;
        var input = new MemoryStream();
        byte[] body = Encoding.UTF8.GetBytes(sent);
        input.Write(BitConverter.GetBytes(body.Length));
        input.Write(body);
        input.Position = 0;
        var m = await IpcProtocol.ReadAsync(input, ct);
        Assert.Equal(JsonSerializer.Deserialize<IpcMessage>(body, ReflectionWeb)! with { Args = m!.Args }, m);

        var output = new MemoryStream();
        await IpcProtocol.WriteAsync(output, m, ct);
        Assert.Equal(written, Encoding.UTF8.GetString(output.ToArray().AsSpan(4)));
    }
}
