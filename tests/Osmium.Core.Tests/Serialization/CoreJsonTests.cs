using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Osmium.Core.Planning;
using Osmium.Core.Serialization;

namespace Osmium.Core.Tests.Serialization;

/// <summary>
/// Core's compile-time JSON metadata writes exactly the bytes the reflection-based serializer wrote with the same
/// options, and reads what it read: rules.json (with its relaxed encoder) and the plan log stored in archives.
/// </summary>
public class CoreJsonTests
{
    /// <summary>The options rules.json was read and written with before the generated metadata, resolved by reflection.</summary>
    private static readonly JsonSerializerOptions ReflectionRules = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private static readonly JsonSerializerOptions ReflectionDefaults = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    /// <summary>A rules document as Osmium 0.1.1 wrote and people edit it: comments, trailing commas, escapes, every member.</summary>
    internal const string Rules011 = """
        {
          // rules with characters the default encoder escapes
          "version": 1,
          "rules": [
            {
              "id": "r1", "description": "Logs & dumps <big> 'quoted' + \"double\" — Ünïcødé 日本語 \u0026 \u003C",
              "enabled": true, "priority": 5,
              "match": { "globs": ["*.log", "C++/**/*.h", "a&b/<x>"], "extensions": [".txt"], "minSize": 9223372036854775807, "kinds": ["text"] },
              "actions": { "pipeline": "text+cm(mem=24)", "forbidCodecs": [], "params": { "cm.mem": "24", "lzma.dict": "64M" }, "solid": "group" },
              "origin": { "type": "tuned", "at": "2026-11-01T12:34:56.789Z", "originalSize": 1000, "measuredSize": 900, "note": "tab\there\u0001" },
            },
            { "id": "r2", "enabled": false, "match": { "path": "x/y", "regex": "^a.*\\.bin$", "maxSize": 0 }, "actions": { "exclude": true, "store": false, "forbidFilters": ["x86"] } },
            { "id": "r3" },
          ],
        }
        """;

    /// <summary>What Osmium wrote back for <see cref="Rules011"/> before the generated metadata (recorded).</summary>
    private const string Rules011Written = """
        {
          "version": 1,
          "rules": [
            {
              "id": "r1",
              "description": "Logs & dumps <big> 'quoted' + \"double\" — Ünïcødé 日本語 & <",
              "enabled": true,
              "priority": 5,
              "match": {
                "globs": [
                  "*.log",
                  "C++/**/*.h",
                  "a&b/<x>"
                ],
                "extensions": [
                  ".txt"
                ],
                "minSize": 9223372036854775807,
                "kinds": [
                  "text"
                ]
              },
              "actions": {
                "pipeline": "text+cm(mem=24)",
                "forbidCodecs": [],
                "solid": "group",
                "params": {
                  "cm.mem": "24",
                  "lzma.dict": "64M"
                }
              },
              "origin": {
                "type": "tuned",
                "at": "2026-11-01T12:34:56.789Z",
                "originalSize": 1000,
                "measuredSize": 900,
                "note": "tab\there\u0001"
              },
              "needsAnalysis": true
            },
            {
              "id": "r2",
              "enabled": false,
              "priority": 0,
              "match": {
                "path": "x/y",
                "regex": "^a.*\\.bin$",
                "maxSize": 0
              },
              "actions": {
                "store": false,
                "exclude": true,
                "forbidFilters": [
                  "x86"
                ]
              },
              "needsAnalysis": false
            },
            {
              "id": "r3",
              "enabled": true,
              "priority": 0,
              "match": {},
              "actions": {},
              "needsAnalysis": false
            }
          ]
        }
        """;

    private static string Lines(string text) => text.ReplaceLineEndings(Environment.NewLine);

    [Fact]
    public void TheRulesDocumentOf011LoadsAndWritesBackAsBefore()
    {
        var rs = RuleSet.Parse(Rules011);
        Assert.Equal(Lines(Rules011Written), rs.ToJson());
        Assert.Equal(JsonSerializer.Serialize(JsonSerializer.Deserialize<RuleSet>(Rules011, ReflectionRules), ReflectionRules), rs.ToJson());

        string path = Path.Combine(Path.GetTempPath(), "osmium-rules-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, Rules011);
            var loaded = RuleSet.Load(path);
            loaded.Save(path);
            Assert.Equal(Lines(Rules011Written), File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    public static TheoryData<string> RuleSamples() => new()
    {
        Rules011,
        "{}",
        """{ "version": 2, "rules": [] }""",
        """{ "rules": [ { "id": "", "description": "<>&'+\"\\ \u0000 \u001F \u007F \u0085 \u2028 \u2029 \uD83D\uDE00 é", "priority": -2147483648, "match": { "minSize": -9223372036854775808, "maxSize": 1, "globs": [], "kinds": [] }, "actions": { "params": {} } } ] }""",
        """{ "rules": [ { "id": "x", "origin": { "type": null, "at": "0001-01-01T00:00:00", "note": "" } }, { "id": "y", "origin": { "at": "9999-12-31T23:59:59.9999999Z", "originalSize": 0 } } ] }""",
    };

    [Theory]
    [MemberData(nameof(RuleSamples))]
    public void RulesAreWrittenAndReadAsByReflection(string json)
    {
        var generated = JsonSerializer.Deserialize(json, CoreRulesJson.Relaxed.RuleSet)!;
        var reflected = JsonSerializer.Deserialize<RuleSet>(json, ReflectionRules)!;
        string a = JsonSerializer.Serialize(generated, CoreRulesJson.Relaxed.RuleSet);
        Assert.Equal(JsonSerializer.Serialize(reflected, ReflectionRules), a);
        Assert.Equal(JsonSerializer.Serialize(generated, ReflectionRules), a);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(reflected, ReflectionRules), JsonSerializer.SerializeToUtf8Bytes(generated, CoreRulesJson.Relaxed.RuleSet));
    }

    [Fact]
    public void RulesBuiltInCodeAreWrittenAsByReflection()
    {
        var rs = new RuleSet
        {
            Version = int.MaxValue,
            Rules =
            [
                new Rule
                {
                    Id = "αβγ", Description = null, Enabled = false, Priority = int.MinValue,
                    Match = new RuleMatch { Path = "a/b", Globs = ["<&>", "'+'"], Regex = "\\d+", Extensions = [], MinSize = long.MinValue, MaxSize = long.MaxValue, Kinds = ["image", "audio"] },
                    Actions = new RuleActions { Pipeline = "lzma", Store = true, Exclude = false, ForbidCodecs = ["cm"], ForbidFilters = [], Solid = "file", Params = new() { ["a"] = "\u0001\n\t", ["日本"] = "" } },
                    Origin = new RuleOrigin { Type = "manual", At = new DateTime(2026, 12, 2, 1, 2, 3, 456, DateTimeKind.Utc).AddTicks(7), OriginalSize = 0, MeasuredSize = null, Note = "\uD83D\uDE00" },
                },
                new Rule { Id = "plain" },
            ],
        };
        Assert.Equal(JsonSerializer.Serialize(rs, ReflectionRules), rs.ToJson());
    }

    [Fact]
    public void AnUnknownRuleMemberIsRefusedAsBefore()
    {
        const string json = """{ "version": 1, "rules": [ { "id": "r1", "colour": "red" } ] }""";
        var before = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RuleSet>(json, ReflectionRules));
        // Now a FormatException that says where, around the same JSON error.
        var now = Assert.Throws<FormatException>(() => RuleSet.Parse(json));
        Assert.Equal(before.Message, Assert.IsType<JsonException>(now.InnerException).Message);
    }

    [Fact]
    public void TheRelaxedEncoderKeepsEditableCharactersReadable()
    {
        var rs = new RuleSet { Rules = [new Rule { Id = "r", Description = "<a> & 'b' + \"c\" é 日本 \u0001" }] };
        string json = rs.ToJson();
        Assert.Contains("\"description\": \"<a> & 'b' + \\\"c\\\" é 日本 \\u0001\"", json, StringComparison.Ordinal);
    }

    public static TheoryData<string[]> PlanLogs() => new()
    {
        Array.Empty<string>(),
        new[] { "group 0: text, 3 unit(s), 1,234 bytes, e.g. UTF-8 text", "  rule: r1 (global) <*.log> & 'x' + y", "  order: by name" },
        new[] { "", "\u0000\u0001\u001F\u007F", "é ü 日本語 \uD83D\uDE00", "\\ \" / \t\r\n", "\u2028\u2029" },
    };

    [Theory]
    [MemberData(nameof(PlanLogs))]
    public void ThePlanLogStoredInArchivesHasTheSameBytes(string[] lines)
    {
        var list = lines.ToList();
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(list, ReflectionDefaults), JsonSerializer.SerializeToUtf8Bytes(list, CoreJson.Default.ListString));
    }

    [Fact]
    public void ThePlanLogBytesArePinned()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new List<string> { "group 0: <&> 'é'", "" }, CoreJson.Default.ListString);
        Assert.Equal("[\"group 0: \\u003C\\u0026\\u003E \\u0027\\u00E9\\u0027\",\"\"]", Encoding.UTF8.GetString(bytes));
    }
}
