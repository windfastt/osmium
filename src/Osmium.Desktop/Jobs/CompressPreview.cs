using Osmium.Core.Analysis;
using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using Osmium.Desktop.Settings;

namespace Osmium.Desktop.Jobs;

/// <summary>
/// What the Compress page shows and sends for its list, computed the way the job computes it: the Plan column from the
/// same plan options (settings overrides, the codec and filter switches, global rules and the page's patches), the
/// archive paths the scanner gives each input, and patches keyed to those paths.
/// </summary>
public static class CompressPreview
{
    /// <summary>The archive path the scanner gives each input, in order: its name, and "name (2)" when another input
    /// already took that name (two "readme.txt" from different folders).</summary>
    public static IReadOnlyList<string> RootNames(IReadOnlyList<string> inputs)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(inputs.Count);
        foreach (var input in inputs)
        {
            string full = Path.GetFullPath(input.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string root = Path.GetFileName(full);
            if (string.IsNullOrEmpty(root)) root = "root";
            string unique = root;
            for (int i = 2; !used.Add(unique); i++) unique = $"{root} ({i})";
            names.Add(unique);
        }
        return names;
    }

    /// <summary>A patch from the Compress page as a job rule for the input at <paramref name="rootName"/> (its archive
    /// path): "store", "exclude", or a pipeline. A folder's patch covers everything below it. The rule is held to that
    /// archive path, so a same-named file or folder inside another input is left alone.</summary>
    public static Rule PatchRule(string rootName, bool isFolder, string patch, bool global = false)
    {
        var match = new RuleMatch();
        string leaf = rootName;
        if (global) match.Globs = [isFolder ? $"**/{leaf}/**" : $"**/{leaf}"];
        else if (isFolder) { match.Globs = [rootName + "/**"]; match.Rooted = true; } // '*' and '?' cannot occur in Windows names
        else { match.Path = rootName; match.Rooted = true; }
        var actions = patch switch
        {
            "store" => new RuleActions { Store = true },
            "exclude" => new RuleActions { Exclude = true },
            _ => new RuleActions { Pipeline = patch, Solid = "own" },
        };
        return new Rule
        {
            Id = (global ? "patch-" : "job-") + rootName.ToLowerInvariant(),
            Description = "Manual patch from the Compress page",
            Match = match, Actions = actions,
            Origin = new RuleOrigin { Type = "manual", At = DateTime.UtcNow },
        };
    }

    /// <summary>The job rules for a list of inputs and the patches set on some of them (keyed by the input's path as
    /// listed): one rule per patched input, held to the archive path <see cref="RootNames"/> gives it.</summary>
    public static List<Rule> PatchRules(IReadOnlyList<string> inputs, IReadOnlyDictionary<string, string> patches)
    {
        var roots = RootNames(inputs);
        var rules = new List<Rule>();
        for (int i = 0; i < inputs.Count; i++)
            if (patches.TryGetValue(inputs[i], out var patch))
                rules.Add(PatchRule(roots[i], Directory.Exists(inputs[i]), patch));
        return rules;
    }

    /// <summary>How many files the page analyses at once: as many as the job's planner analyses with these settings
    /// (Performance → Threads, at most eight).</summary>
    public static int AnalysisDegree(OsmiumSettings s) => Planner.AnalysisDegree(JobManager.PlanThreads(s));

    /// <summary>
    /// The Plan column for one file: "Patched: …" for the page's own patch, "Left out by a rule", "Stored (rule)",
    /// "Pipeline …" for a rule that forces one, "auto" before the file is analysed, then the planner's own default for
    /// its kind ("auto: lzma(…)") or "auto: trials among N pipelines", never naming a codec the settings forbid.
    /// </summary>
    public static string PlanText(OsmiumSettings s, string profile, IReadOnlyList<Rule> patches, RuleSet globalRules,
        string relPath, long size, FileAnalysis? analysis, string? ownPatch)
    {
        if (ownPatch is not null) return "Patched: " + ownPatch;
        var po = JobManager.BuildPlanOptions(s, new JobRequest { Profile = profile, Patches = [.. patches] }, globalRules, null);
        var reg = MethodRegistry.Default;
        var rules = po.Rules.Resolve(relPath, size, analysis, reg);
        if (rules.Exclude) return "Left out by a rule";
        if (rules.Pipeline is { } forced) return forced.IsStore ? "Stored (rule)" : "Rule: " + Short(rules.Apply(forced));
        if (analysis is null) return "auto";
        var p = po.Profile;
        var allowed = Candidates.For(analysis.Class, analysis, p, reg).Select(rules.Apply).Distinct()
            .Where(rules.Allows)
            .Where(c => !c.Experimental || po.AllowExperimental)
            .Where(c => p.AllowCm || !MethodIds.IsContextMixing(c.Codec.Method.Id))
            .ToList();
        if (allowed.Count == 0) allowed.Add(PipelineSpec.Parse("zstd(level=19)", reg));
        if (p.Rungs.Length == 0 || size < 4096)
            return "auto: " + Short(allowed.FirstOrDefault(c => !MethodIds.IsContextMixing(c.Codec.Method.Id)) ?? allowed[0]);
        return $"auto: trials among {Math.Min(p.MaxCandidates, allowed.Count)} pipelines";
    }

    /// <summary>A pipeline by its stages' names, without their settings: "x86 + lzma".</summary>
    public static string Short(PipelineSpec spec) => string.Join(" + ", spec.Stages.Select(s => s.Method.Name));

    /// <summary>Extensions (no dot, lower case) a ZIP file made by Osmium stores as they are, because they are
    /// compressed already: the Plan column says "ZIP: stored" for them, "ZIP: Deflate" for the rest.</summary>
    public static string ZipPlanText(string path, IReadOnlySet<string> storedExtensions) =>
        storedExtensions.Contains(Path.GetExtension(path).TrimStart('.').ToLowerInvariant()) ? "ZIP: stored" : "ZIP: Deflate";
}
