using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Osmium.Desktop.Ipc;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Serialization;

/// <summary>
/// Desktop's part of the parity document: a sample of every type in Desktop's compile-time JSON contexts, the settings
/// and history samples read and written again, and every settings descriptor. Written by whichever build runs it, so
/// that a native build's document can be compared byte for byte with the same machine's JIT build, where a property
/// lost without an error shows up as a difference.
/// </summary>
internal static class DesktopParity
{
    /// <summary>A settings document as people edit it: comments, trailing commas, enums by name, case and number, and
    /// members from a newer version.</summary>
    internal const string SettingsSample = """
        {
          // a sample settings document
          "schemaVersion": 1,
          "general": { "theme": "Dark", "notifications": "failuresOnly", "closeButton": 1, "output": "Folder",
            "outputFolder": "D:\\Archives\\Ünïcødé <&> 'q' \"dq\" \t tab", "startWithWindows": false },
          "compression": { "profile": "Ultra", "dedup": "Chunks", "excludes": [], "blockSizeMiB": 64, "decodeSpeedWeight": "Strong" },
          "codecs": { "cmMemoryBits": 26, "allowCm": false },
          "performance": { "threads": 2, "priority": 0, "memoryLimitMiB": 2147483647 },
          "security": { "protection": "compatible", "kdfIterations": 600000, "encryptByDefault": true },
          "integration": { "quickProfiles": [], "coalesceMs": 0 },
          "watch": { "enabled": true, "folders": [ { "path": "C:\\In\\日本語", "minSize": 9007199254740993, "profile": "Max", "settleSeconds": -1 } ] },
          "cluster": { "workers": ["10.0.0.2:46510", "host\u0001name"], "workerPort": 46511 },
          "experimental": { "enabled": true },
          "futureThing": { "a": [1, 2.5, null, -0.0, 1e300], "b": "\u0001\u2028<>&", "c": {} },
          "zFuture": 1.0e3,
        }
        """;

    /// <summary>A history document: a record from 0.1.1 (no Recycle member) and one as written today.</summary>
    internal const string HistorySample = """
        [{"Name":"Report \u00FC\u0001 <&>.osa","Kind":0,"State":3,"In":9007199254740993,"Out":12345,"Output":"C:\\Out\\Report.osa","Created":"2026-03-04T05:06:07.1234567Z","Seconds":1.5,"Error":null},
         {"Name":"r","Kind":2,"State":4,"In":1,"Out":2,"Output":null,"Created":"2026-11-30T10:00:00","Seconds":1E-07,"Error":"Wrong password \"x\"\n日本","Recycle":{"Moved":3,"Kept":1,"Gone":0,"Others":2}}]
        """;

    /// <summary>Writes Desktop's part as properties of the JSON object <paramref name="w"/> is inside.</summary>
    internal static void Write(Utf8JsonWriter w)
    {
        var settings = DesktopSettingsJson.Default.OsmiumSettings;
        var history = DesktopJson.Default.ListHistoryEntry;
        var ipc = DesktopIpcJson.Default.IpcMessage;

        w.WriteStartObject("desktopJson");
        w.WriteString("settingsDefault", JsonSerializer.Serialize(new OsmiumSettings(), settings));
        w.WriteString("settingsReadAndWritten", JsonSerializer.Serialize(JsonSerializer.Deserialize(SettingsSample, settings), settings));
        w.WriteString("settingsCloned", JsonSerializer.Serialize(JsonSerializer.Deserialize(SettingsSample, settings)!.Clone(), settings));
        w.WriteString("historyReadAndWritten", JsonSerializer.Serialize(JsonSerializer.Deserialize(HistorySample, history), history));
        w.WriteString("history", JsonSerializer.Serialize(new List<JobManager.HistoryEntry>
        {
            new("<&> 'é' 日本", JobKind.Compress, JobState.Completed, long.MaxValue, 0, "C:\\a.osa",
                new DateTime(2026, 12, 2, 3, 4, 5, DateTimeKind.Utc), 0.1 + 0.2, null, new RecycleSummary(2, 1)),
            new("", JobKind.Test, JobState.Canceled, -1, -1, null, DateTime.MinValue, 0, "\u0001"),
        }, history));
        w.WriteString("ipc", Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(new IpcMessage
        {
            Type = "invoke", Verb = "compress-dialog", Profile = "Ultra <&> é", Args = ["C:\\a\\b.txt", "/x/y"], Cwd = "C:\\", Page = "jobs",
        }, ipc)));
        w.WriteString("ipcRead", Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(
            JsonSerializer.Deserialize("""{"V":"2","TYPE":"show","Page":"jobs","Args":[],"extra":{"x":1}}"""u8, ipc)!, ipc)));
        w.WriteEndObject();

        var all = SettingReflector.Describe(new OsmiumSettings());
        w.WriteNumber("descriptorCount", all.Count);
        w.WriteStartArray("descriptors");
        foreach (var d in all)
        {
            w.WriteStartObject();
            w.WriteString("key", d.Key);
            w.WriteString("category", d.Category);
            w.WriteString("type", d.ValueType.FullName);
            w.WriteString("label", d.Label);
            w.WriteString("group", d.Group);
            w.WriteString("description", d.Description);
            w.WriteString("attributes", string.Join("|", Show(d.Min), Show(d.Max), Show(d.Step), d.Unit, d.Experimental, d.RequiresRestart,
                d.Advanced, d.Dangerous, d.WarningText, d.WarnWhenOff, d.VisibleWhen, d.EnabledWhen, d.Editor, d.Keywords));
            w.WriteString("default", Show(d.Default));
            w.WriteString("value", Show(d.Get()));
            w.WriteString("choices", d.Choices is null ? null : string.Join(",", d.Choices));
            w.WriteString("validator", d.TextValidator is null ? null : d.TextValidator("x") ?? "valid");
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("categories");
        foreach (var c in SettingReflector.Categories(new OsmiumSettings()))
            w.WriteStringValue(string.Create(CultureInfo.InvariantCulture, $"{c.Order} {c.Name} {c.Glyph} {c.Description}"));
        w.WriteEndArray();
    }

    private static string Show(object? v) => v switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        IEnumerable e => "[" + string.Join(",", e.Cast<object?>().Select(Show)) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };
}
