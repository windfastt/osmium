using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace Osmium.Ui.Tests.Licences;

/// <summary>
/// The licence rules for every package the window and tray projects (and their tests) resolve: an SPDX expression
/// whose terms are all allowed (for AND) or one of which is allowed (for OR), or a licence file whose SHA-256 is on the
/// reviewed list; every native binary listed with its components; no package Osmium must not use.
/// </summary>
internal static class LicenceCheck
{
    public static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
        { "MIT", "BSD-2-Clause", "BSD-3-Clause", "Apache-2.0", "Zlib", "ISC", "0BSD" };

    /// <summary>Licence exceptions (SPDX WITH) that were reviewed, each with why it is allowed.</summary>
    public static readonly HashSet<string> AllowedExceptions = new(StringComparer.Ordinal)
    {
        // LLVM's exception only grants permissions beyond Apache-2.0 (LLVM libc++ inside ANGLE's library).
        "LLVM-exception",
    };

    /// <summary>Package ids that never pass, whatever their licence (paid or not MIT-licensed components).</summary>
    public static readonly string[] Forbidden = ["TreeDataGrid", "Accelerate", "XPF"];

    /// <summary>Words a note must not contain: notes say what a licence covers, nothing about how the work is organised.</summary>
    public static readonly string[] ProcessWords = ["agent", "integrator", "brief", "round", "reviewer", "workstream", "W0", "F1", "prototype"];

    /// <summary>The packages the tray process must never resolve: it loads no UI framework.</summary>
    public static readonly string[] UiFramework = ["Avalonia", "SkiaSharp", "HarfBuzzSharp"];

    /// <summary>
    /// Whether an SPDX expression passes; <paramref name="chosen"/> names the terms Osmium takes (for OR, the first
    /// allowed one). Malformed expressions fail.
    /// </summary>
    public static bool ExpressionPasses(string expression, out IReadOnlyList<string> chosen)
    {
        var tokens = Tokenize(expression);
        int pos = 0;
        var result = ParseOr(tokens, ref pos);
        chosen = result ?? [];
        return result is not null && pos == tokens.Count;
    }

    private static List<string> Tokenize(string s)
    {
        var tokens = new List<string>();
        foreach (var part in s.Replace("(", " ( ", StringComparison.Ordinal).Replace(")", " ) ", StringComparison.Ordinal)
                     .Split(' ', StringSplitOptions.RemoveEmptyEntries))
            tokens.Add(part);
        return tokens;
    }

    // Each Parse returns the chosen terms when the sub-expression passes, null when it does not.
    private static List<string>? ParseOr(List<string> t, ref int pos)
    {
        List<string>? best = null;
        bool any = false;
        do
        {
            if (any) pos++; // OR
            var part = ParseAnd(t, ref pos);
            if (pos < 0) return null;
            best ??= part;
            any = true;
        } while (pos < t.Count && t[pos] == "OR");
        return best;
    }

    private static List<string>? ParseAnd(List<string> t, ref int pos)
    {
        var all = new List<string>();
        bool ok = true, first = true;
        do
        {
            if (!first) pos++; // AND
            first = false;
            var part = ParseAtom(t, ref pos);
            if (pos < 0) return null;
            if (part is null) ok = false; else all.AddRange(part);
        } while (pos < t.Count && t[pos] == "AND");
        return ok ? all : null;
    }

    private static List<string>? ParseAtom(List<string> t, ref int pos)
    {
        if (pos >= t.Count || t[pos] is "AND" or "OR" or "WITH" or ")") { pos = -1; return null; }
        if (t[pos] == "(")
        {
            pos++;
            var inner = ParseOr(t, ref pos);
            if (pos < 0 || pos >= t.Count || t[pos] != ")") { pos = -1; return null; }
            pos++;
            return inner;
        }
        string id = t[pos++];
        bool ok = Allowed.Contains(id);
        if (pos < t.Count && t[pos] == "WITH")
        {
            if (pos + 1 >= t.Count) { pos = -1; return null; }
            string exception = t[pos + 1];
            pos += 2;
            ok &= AllowedExceptions.Contains(exception);
            id += " WITH " + exception;
        }
        return ok ? [id] : null;
    }

    public sealed record Reviewed(string Package, string Version, string File, string Sha256, string Licence, string Note);

    public static IReadOnlyList<Reviewed> LoadReviewed(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.EnumerateArray().Select(e => new Reviewed(e.GetProperty("package").GetString()!, e.GetProperty("version").GetString()!,
            e.GetProperty("file").GetString()!, e.GetProperty("sha256").GetString()!, e.GetProperty("licence").GetString()!,
            e.GetProperty("note").GetString()!)).ToList();
    }

    /// <summary>The problem with a package's licence, or null when it passes.</summary>
    /// <param name="nuspec">The package's .nuspec text.</param>
    /// <param name="fileHash">The SHA-256 (lower-case hex) of a file in the package, by its relative path; null when missing.</param>
    public static string? PackageProblem(string id, string version, string nuspec, Func<string, string?> fileHash, IReadOnlyList<Reviewed> reviewed)
    {
        if (Forbidden.Any(f => id.Contains(f, StringComparison.OrdinalIgnoreCase))) return $"{id} {version}: never allowed";
        var root = XDocument.Parse(nuspec).Root!;
        var license = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "license");
        if (license is null) return $"{id} {version}: no licence in its nuspec";
        string type = (string?)license.Attribute("type") ?? "";
        string value = license.Value.Trim();
        if (type == "expression")
            return ExpressionPasses(value, out _) ? null : $"{id} {version}: licence {value} is not allowed";
        if (type == "file")
        {
            var entry = reviewed.FirstOrDefault(r => r.Package.Equals(id, StringComparison.OrdinalIgnoreCase) && r.Version == version && r.File == value);
            if (entry is null) return $"{id} {version}: licence file {value} not reviewed";
            return fileHash(value) == entry.Sha256 ? null : $"{id} {version}: licence file {value} changed since it was reviewed";
        }
        return $"{id} {version}: licence of unknown type '{type}'";
    }

    public static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>The note's process words, if any.</summary>
    public static IEnumerable<string> ProcessWordsIn(string note) =>
        ProcessWords.Where(w => System.Text.RegularExpressions.Regex.IsMatch(note, $@"\b{w}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
}
