using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Osmium.Core.Analysis;
using Osmium.Core.Pipeline;
using Osmium.Core.Serialization;

namespace Osmium.Core.Planning;

/// <summary>
/// gitignore-style globs over archive-relative paths ("/" separated, case-insensitive). An archive path starts with the
/// name of the folder or file the user chose; a glob is matched against the whole path and against the path below that
/// first name, so "build/**" excludes the build folder of a chosen project folder, and a leading "/" anchors a glob at
/// the chosen folder ("/.env" is that folder's .env only). A glob without "/" matches a name at any depth. "*" and "?"
/// stay within one name; "**" crosses folders and any character.
/// </summary>
public static class Glob
{
    public static Regex ToRegex(string glob)
    {
        var sb = new StringBuilder(@"\A");
        bool anchored = glob.Contains('/');
        if (glob.StartsWith('/')) glob = glob[1..];
        if (!anchored) sb.Append("(?:.*/)?");
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                    else sb.Append(".*");
                }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append(@"\z");
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking);
    }

    /// <summary>Whether <paramref name="glob"/> (from <see cref="ToRegex"/>) matches the archive path
    /// <paramref name="relPath"/> or the part of it below its first name.</summary>
    public static bool IsMatch(Regex glob, string relPath)
    {
        if (glob.IsMatch(relPath)) return true;
        int slash = relPath.IndexOf('/');
        return slash >= 0 && glob.IsMatch(relPath.AsSpan(slash + 1));
    }

    /// <summary>A path as a user may write it ("data\a.pak", "/data/a.pak") in the form of an archive path.</summary>
    public static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
}

public sealed class RuleMatch
{
    public string? Path { get; set; }
    public string[]? Globs { get; set; }
    public string? Regex { get; set; }
    public string[]? Extensions { get; set; }
    public long? MinSize { get; set; }
    public long? MaxSize { get; set; }
    /// <summary>FileKind or CompatClass names (e.g. "Text", "CodeX86", "Compressed").</summary>
    public string[]? Kinds { get; set; }
    /// <summary>When true, <see cref="Path"/> and <see cref="Globs"/> name the whole archive path from its first name
    /// only, never the part below it: a rule for the chosen file "readme.txt" then leaves "docs/readme.txt" alone.
    /// Unset, they also match below the first name.</summary>
    public bool? Rooted { get; set; }
}

public sealed class RuleActions
{
    /// <summary>Forced pipeline in text form, e.g. <c>delta(stride=4)+lzma(dict=128M)</c>.</summary>
    public string? Pipeline { get; set; }
    public bool? Store { get; set; }
    public bool? Exclude { get; set; }
    public string[]? ForbidCodecs { get; set; }
    public string[]? ForbidFilters { get; set; }
    /// <summary>"auto", "own" (file gets its own block) or "group:&lt;name&gt;".</summary>
    public string? Solid { get; set; }
    /// <summary>Parameter overrides applied to whatever pipeline is chosen, e.g. "lzma.dict": "256M".</summary>
    public Dictionary<string, string>? Params { get; set; }
}

public sealed class RuleOrigin
{
    public string? Type { get; set; }          // "tuned", "manual", "imported"
    public DateTime? At { get; set; }
    public long? OriginalSize { get; set; }
    public long? MeasuredSize { get; set; }
    public string? Note { get; set; }
}

public sealed class Rule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string? Description { get; set; }
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; }
    public RuleMatch Match { get; set; } = new();
    public RuleActions Actions { get; set; } = new();
    public RuleOrigin? Origin { get; set; }

    [JsonIgnore] internal int Layer { get; set; }
    [JsonIgnore] internal int Order { get; set; }
    [JsonIgnore] private Regex[]? _globs;
    [JsonIgnore] private Regex? _regex;

    public bool NeedsAnalysis => Match.Kinds is { Length: > 0 };

    /// <summary>A rule's path names the whole archive path, or (unless the rule is rooted) the path below the chosen
    /// folder.</summary>
    private static bool PathMatches(string path, string relPath, bool rooted)
    {
        if (string.Equals(path, relPath, StringComparison.OrdinalIgnoreCase)) return true;
        if (rooted) return false;
        int slash = relPath.IndexOf('/');
        return slash >= 0 && relPath.AsSpan(slash + 1).Equals(path, StringComparison.OrdinalIgnoreCase);
    }

    public bool Matches(string relPath, long size, FileAnalysis? a)
    {
        if (!Enabled) return false;
        var m = Match;
        bool rooted = m.Rooted == true;
        if (m.Path is not null && !PathMatches(Glob.Normalize(m.Path), relPath, rooted)) return false;
        if (m.Globs is { Length: > 0 })
        {
            _globs ??= m.Globs.Select(Glob.ToRegex).ToArray();
            if (!_globs.Any(g => rooted ? g.IsMatch(relPath) : Glob.IsMatch(g, relPath))) return false;
        }
        if (m.Regex is not null)
        {
            // No time limit: the engine is linear in the path's length, and a limit counts the wall clock, so on a busy
            // machine the first match (which builds the matcher's states) could throw instead of answering.
            _regex ??= new Regex(m.Regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);
            if (!_regex.IsMatch(relPath)) return false;
        }
        if (m.Extensions is { Length: > 0 })
        {
            string ext = System.IO.Path.GetExtension(relPath).TrimStart('.');
            if (!m.Extensions.Any(e => string.Equals(e.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase))) return false;
        }
        if (m.MinSize is { } mn && size < mn) return false;
        if (m.MaxSize is { } mx && size > mx) return false;
        if (m.Kinds is { Length: > 0 })
        {
            if (a is null) return false;
            if (!m.Kinds.Any(k => string.Equals(k, a.Kind.ToString(), StringComparison.OrdinalIgnoreCase)
                                || string.Equals(k, a.Class.ToString(), StringComparison.OrdinalIgnoreCase))) return false;
        }
        return true;
    }
}

/// <summary>The resolved per-file outcome of all matching rules, with provenance for "explain".</summary>
public sealed class EffectiveRules
{
    public PipelineSpec? Pipeline { get; set; }
    public bool Exclude { get; set; }
    public string Solid { get; set; } = "auto";
    public HashSet<string> ForbidCodecs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ForbidFilters { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, long> Params { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Provenance { get; } = [];
    /// <summary>For each of <see cref="Params"/>, the rank of the rule that set it; and the rank of the rule that set
    /// <see cref="Pipeline"/> (-1 when none did), so that <see cref="Forced"/> lets a higher rule's pipeline keep the
    /// values it writes out.</summary>
    internal Dictionary<string, int> ParamRank { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal int PipelineRank { get; set; } = -1;
    public bool Any => Pipeline is not null || Exclude || Solid != "auto" || ForbidCodecs.Count > 0 || ForbidFilters.Count > 0 || Params.Count > 0;

    public string Key => $"{Pipeline}|{Solid}|{string.Join(',', ForbidCodecs.Order())}|{string.Join(',', ForbidFilters.Order())}|{string.Join(',', Params.OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value))}";

    /// <summary>Whether a rule sets <paramref name="method"/>'s parameter <paramref name="name"/> (by its own name or its
    /// family's), which the parameter search then leaves as it is.</summary>
    public bool Fixes(string method, string name) =>
        Params.ContainsKey(method + "." + name) || Params.ContainsKey(MethodFamily.Of(method) + "." + name);

    /// <summary>False when a stage is forbidden by its own name or its family's (forbidding x86 also forbids x86v2).</summary>
    public bool Allows(PipelineSpec spec) =>
        !spec.Stages.Any(s =>
        {
            var forbid = s.Method.Kind == MethodKind.Codec ? ForbidCodecs : ForbidFilters;
            return forbid.Contains(s.Method.Name) || forbid.Contains(MethodFamily.Of(s.Method.Name));
        });

    /// <summary>Applies "codec.param" overrides to a spec (unknown names are ignored). A family name also reaches its
    /// newer members ("cm.limit" sets cm2's limit); the method's own name wins over its family's.</summary>
    public PipelineSpec Apply(PipelineSpec spec) => Apply(spec, keepBelow: -1);

    /// <summary>The forced <see cref="Pipeline"/> with the rules' parameters: those of rules ranked above the one that
    /// set the pipeline apply to it; those ranked below apply only to parameters its text leaves out.</summary>
    public PipelineSpec Forced() => Apply(Pipeline!, PipelineRank);

    private PipelineSpec Apply(PipelineSpec spec, int keepBelow)
    {
        if (Params.Count == 0) return spec;
        var stages = spec.Stages.Select(s =>
        {
            var p = s.Params;
            string family = MethodFamily.Of(s.Method.Name);
            string[] prefixes = family.Equals(s.Method.Name, StringComparison.OrdinalIgnoreCase) ? [s.Method.Name] : [family, s.Method.Name];
            foreach (string prefix in prefixes)
                foreach (var kv in Params)
                {
                    int dot = kv.Key.IndexOf('.');
                    if (dot <= 0) continue;
                    if (!kv.Key[..dot].Equals(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string name = kv.Key[(dot + 1)..].ToLowerInvariant();
                    if (keepBelow >= 0 && ParamRank.GetValueOrDefault(kv.Key) < keepBelow && s.Params.Contains(name)) continue;
                    if (s.Method.Params.Any(d => d.Name == name)) p = p.With(name, kv.Value);
                }
            return new StageSpec(s.Method, p);
        });
        return new PipelineSpec(stages);
    }
}

/// <summary>Rule set with precedence layer → priority → file order (later wins); forbid lists are unioned and
/// Exclude from any rule wins.</summary>
public sealed class RuleSet
{
    public const int LayerBuiltIn = 0, LayerGlobal = 1, LayerJob = 2;

    public int Version { get; set; } = 1;
    public List<Rule> Rules { get; set; } = [];

    private static JsonTypeInfo<RuleSet> Json => CoreRulesJson.Relaxed.RuleSet;

    public static RuleSet Load(string path, int layer = LayerGlobal) => Read(File.ReadAllText(path), layer, System.IO.Path.GetFileName(path));

    public static RuleSet Parse(string json, int layer = LayerJob) => Read(json, layer, "the rules");

    /// <summary>A rules document: JSON that is not valid is a <see cref="FormatException"/> naming the line and the
    /// position; "rules": null means no rules; a rule that is null is refused, with its number.</summary>
    private static RuleSet Read(string json, int layer, string what)
    {
        RuleSet rs;
        try { rs = JsonSerializer.Deserialize<RuleSet>(json, Json) ?? new RuleSet(); }
        catch (JsonException e)
        {
            string where = e.LineNumber is { } line ? $" at line {line + 1}, position {(e.BytePositionInLine ?? 0) + 1}" : "";
            throw new FormatException($"{what} is not valid JSON{where}.", e);
        }
        rs.Rules ??= [];
        int empty = rs.Rules.FindIndex(r => r is null);
        if (empty >= 0) throw new FormatException($"{what}: rule {empty + 1} is null; every rule must be an object.");
        for (int i = 0; i < rs.Rules.Count; i++) { rs.Rules[i].Layer = layer; rs.Rules[i].Order = i; }
        return rs;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public void Save(string path)
    {
        // A unique temporary name, flushed before the move: two saves at once never share one, and a crash leaves
        // the old file or the new one.
        Osmium.Core.IO.AtomicFile.WriteAllText(path, ToJson());
    }

    /// <summary>Assigns a precedence layer to every rule (file order breaks ties within the layer).</summary>
    public RuleSet AtLayer(int layer)
    {
        for (int i = 0; i < Rules.Count; i++) { Rules[i].Layer = layer; Rules[i].Order = i; }
        return this;
    }

    public static RuleSet Combine(params RuleSet?[] sets)
    {
        var all = new RuleSet();
        foreach (var s in sets) if (s is not null) all.Rules.AddRange(s.Rules);
        return all;
    }

    /// <summary>Built-in rules: never recompress archives/media; keep Osmium archives as-is.</summary>
    public static RuleSet BuiltIn()
    {
        var rs = new RuleSet
        {
            Rules =
            [
                new Rule { Id = "builtin-compressed", Description = "Already-compressed formats are stored.",
                    Match = new RuleMatch { Kinds = ["Compressed"] }, Actions = new RuleActions { Store = true } },
            ],
        };
        foreach (var r in rs.Rules) r.Layer = LayerBuiltIn;
        return rs;
    }

    /// <summary>Validates every rule (pipelines parse, regexes compile, globs compile).</summary>
    public List<string> Check(MethodRegistry registry)
    {
        var problems = new List<string>();
        var ids = new HashSet<string>();
        foreach (var r in Rules)
        {
            if (!ids.Add(r.Id)) problems.Add($"{r.Id}: duplicate rule id");
            problems.AddRange(Errors(r, registry));
            if (r.Match is { Path: null, Globs: null or [], Regex: null, Extensions: null or [], MinSize: null, MaxSize: null, Kinds: null or [] })
                problems.Add($"{r.Id}: matches every file");
        }
        return problems;
    }

    /// <summary>
    /// These rules without the ones that would fail when a file is matched or planned (a pipeline, regex, glob or
    /// parameter that does not parse), each named in <paramref name="leftOut"/> with why: rules loaded for a job are
    /// checked once, so one bad rule is reported instead of failing every job.
    /// </summary>
    public RuleSet WithoutInvalid(MethodRegistry registry, out List<string> leftOut)
    {
        leftOut = [];
        var kept = new RuleSet { Version = Version };
        foreach (var r in Rules)
        {
            var errors = Errors(r, registry);
            if (errors.Count == 0) kept.Rules.Add(r);
            else leftOut.Add(string.Join("; ", errors) + " (rule left out)");
        }
        return kept;
    }

    private static List<string> Errors(Rule r, MethodRegistry registry)
    {
        var problems = new List<string>();
        try { if (r.Actions.Pipeline is { } p) PipelineSpec.Parse(p, registry); }
        catch (Exception e) { problems.Add($"{r.Id}: pipeline: {e.Message}"); }
        try { if (r.Match.Regex is { } rx) _ = new Regex(rx, RegexOptions.NonBacktracking); }
        catch (Exception e) { problems.Add($"{r.Id}: regex: {e.Message}"); }
        try { foreach (var g in r.Match.Globs ?? []) Glob.ToRegex(g); }
        catch (Exception e) { problems.Add($"{r.Id}: glob: {e.Message}"); }
        foreach (var kv in r.Actions.Params ?? [])
        {
            try { ParamValues.ParseNumber(kv.Value); }
            catch (ValueOutOfRangeException) { problems.Add($"{r.Id}: param {kv.Key}: '{kv.Value}' is out of range"); }
            catch (Exception) { problems.Add($"{r.Id}: param {kv.Key}: '{kv.Value}' is not a number/size"); }
            if (!kv.Key.Contains('.')) problems.Add($"{r.Id}: param '{kv.Key}' must be method.param (e.g. lzma.dict)");
        }
        return problems;
    }

    public EffectiveRules Resolve(string relPath, long size, FileAnalysis? analysis, MethodRegistry registry)
    {
        var eff = new EffectiveRules();
        var matching = Rules.Where(r => r.Matches(relPath, size, analysis))
            .OrderBy(r => r.Layer).ThenBy(r => r.Priority).ThenBy(r => r.Order).ToList();
        for (int rank = 0; rank < matching.Count; rank++)
        {
            var r = matching[rank];
            var a = r.Actions;
            if (a.Exclude == true) { eff.Exclude = true; eff.Provenance.Add($"exclude ← {r.Id}"); }
            if (a.Store == true) { eff.Pipeline = PipelineSpec.Of(registry.Get("store")); eff.PipelineRank = rank; eff.Provenance.Add($"store ← {r.Id}"); }
            if (a.Pipeline is not null) { eff.Pipeline = PipelineSpec.Parse(a.Pipeline, registry); eff.PipelineRank = rank; eff.Provenance.Add($"pipeline ← {r.Id}"); }
            if (a.Solid is not null) { eff.Solid = a.Solid; eff.Provenance.Add($"solid={a.Solid} ← {r.Id}"); }
            foreach (var c in a.ForbidCodecs ?? []) eff.ForbidCodecs.Add(c);
            foreach (var f in a.ForbidFilters ?? []) eff.ForbidFilters.Add(f);
            foreach (var kv in a.Params ?? [])
            {
                eff.Params[kv.Key] = ParamValues.ParseNumber(kv.Value);
                eff.ParamRank[kv.Key] = rank;
                eff.Provenance.Add($"{kv.Key}={kv.Value} ← {r.Id}");
            }
        }
        if (eff.Pipeline is not null && !eff.Allows(eff.Pipeline))
        {
            eff.Provenance.Add($"forced pipeline {eff.Pipeline} conflicts with a forbid rule; forbid wins");
            eff.Pipeline = null;
        }
        return eff;
    }
}
