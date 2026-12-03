using System.Text.Json;

namespace Osmium.Ui.Tests.Licences;

/// <summary>Every package of the window and tray projects and their tests passes the licence rules, and every native
/// binary is listed with the components it contains.</summary>
public class LicenceTests
{
    private static readonly string[] AppProjects = ["src/Osmium.Ui", "src/Osmium.Tray"];
    private static readonly string[] TestProjects = ["tests/Osmium.Ui.Tests", "tests/Osmium.Tray.Tests"];

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Osmium.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("The repository root was not found.");
    }

    private static string Packages() =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } p ? p
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    private static string LicenceDir => Path.Combine(RepoRoot(), "tests", "Osmium.Ui.Tests", "Licences");

    private static string ProjectPath(string project) => Path.Combine([RepoRoot(), .. project.Split('/')]);

    /// <summary>Every resolved package (id, version) of a project's lock file.</summary>
    private static IEnumerable<(string Id, string Version)> Locked(string project)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(ProjectPath(project), "packages.lock.json")));
        var found = new HashSet<(string, string)>();
        foreach (var fw in doc.RootElement.GetProperty("dependencies").EnumerateObject())
            foreach (var dep in fw.Value.EnumerateObject())
                if (dep.Value.GetProperty("type").GetString() != "Project" && dep.Value.TryGetProperty("resolved", out var v))
                    found.Add((dep.Name, v.GetString()!));
        return found;
    }

    private static string PackageDir(string id, string version) => Path.Combine(Packages(), id.ToLowerInvariant(), version.ToLowerInvariant());

    [Fact]
    public void EveryPackagePassesTheLicenceRules()
    {
        var reviewed = LicenceCheck.LoadReviewed(Path.Combine(LicenceDir, "reviewed-licences.json"));
        var problems = new List<string>();
        foreach (var (id, version) in AppProjects.Concat(TestProjects).SelectMany(Locked).Distinct())
        {
            string dir = PackageDir(id, version);
            string nuspec = Path.Combine(dir, id.ToLowerInvariant() + ".nuspec");
            if (!File.Exists(nuspec)) { problems.Add($"{id} {version}: not in the packages folder (restore first)"); continue; }
            if (LicenceCheck.PackageProblem(id, version, File.ReadAllText(nuspec),
                    f => File.Exists(Path.Combine(dir, f)) ? LicenceCheck.Sha256(Path.Combine(dir, f)) : null, reviewed) is { } p)
                problems.Add(p);
        }
        Assert.Empty(problems);
    }

    [Fact]
    public void TheAppsResolveNoTestFontAndTheTrayNoUiFramework()
    {
        foreach (var project in AppProjects)
            Assert.DoesNotContain(Locked(project), p => p.Id.Equals("Avalonia.Fonts.Inter", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Locked("src/Osmium.Tray"), p => LicenceCheck.UiFramework.Any(f => p.Id.StartsWith(f, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void EveryNativeBinaryIsListedWithItsComponents()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(LicenceDir, "native-components.json")));
        var rids = doc.RootElement.GetProperty("rids").EnumerateArray().Select(r => r.GetString()!).ToList();
        var listed = doc.RootElement.GetProperty("binaries").EnumerateArray().ToDictionary(
            b => $"{b.GetProperty("package").GetString()}/{b.GetProperty("version").GetString()}/{b.GetProperty("path").GetString()}".ToLowerInvariant(),
            b => b);
        var problems = new List<string>();
        foreach (var (id, version) in AppProjects.Concat(TestProjects).SelectMany(Locked).Distinct())
            foreach (var rid in rids)
            {
                string native = Path.Combine(PackageDir(id, version), "runtimes", rid, "native");
                if (!Directory.Exists(native)) continue;
                foreach (var file in Directory.EnumerateFiles(native).Where(f => Path.GetExtension(f) is ".dll" or ".so" or ".dylib"))
                {
                    string key = $"{id}/{version}/runtimes/{rid}/native/{Path.GetFileName(file)}".ToLowerInvariant();
                    if (!listed.TryGetValue(key, out var entry)) { problems.Add("not listed: " + key); continue; }
                    if (entry.GetProperty("sha256").GetString() != LicenceCheck.Sha256(file)) problems.Add("changed since it was listed: " + key);
                    if (entry.GetProperty("components").GetArrayLength() == 0) problems.Add("no components: " + key);
                }
            }
        Assert.Empty(problems);
    }

    [Fact]
    public void NotesSayWhatTheLicenceCovers()
    {
        var notes = LicenceCheck.LoadReviewed(Path.Combine(LicenceDir, "reviewed-licences.json")).Select(r => r.Note)
            .Append(JsonDocument.Parse(File.ReadAllText(Path.Combine(LicenceDir, "native-components.json"))).RootElement.GetProperty("note").GetString()!);
        Assert.Empty(notes.SelectMany(LicenceCheck.ProcessWordsIn));
    }

    // ------------------------------------------------------------------ the rules themselves

    [Theory]
    [InlineData("MIT", "MIT")]
    [InlineData("MIT OR Apache-2.0", "MIT")]
    [InlineData("GPL-2.0-only OR Apache-2.0", "Apache-2.0")]
    [InlineData("Apache-2.0 AND MIT", "Apache-2.0,MIT")]
    [InlineData("(MIT OR GPL-3.0-only) AND BSD-3-Clause", "MIT,BSD-3-Clause")]
    [InlineData("Apache-2.0 WITH LLVM-exception", "Apache-2.0 WITH LLVM-exception")]
    public void AllowedExpressionsPass(string expression, string chosen)
    {
        Assert.True(LicenceCheck.ExpressionPasses(expression, out var terms));
        Assert.Equal(chosen, string.Join(",", terms));
    }

    [Theory]
    [InlineData("GPL-3.0-only")]
    [InlineData("LGPL-2.1-or-later OR GPL-2.0-only")]
    [InlineData("Apache-2.0 AND LGPL-2.1-only")]
    [InlineData("Apache-2.0 WITH Classpath-exception-2.0")]
    [InlineData("GPL-2.0-only WITH LLVM-exception")]
    [InlineData("MIT AND")]
    [InlineData("(MIT")]
    [InlineData("")]
    public void OtherExpressionsFail(string expression) => Assert.False(LicenceCheck.ExpressionPasses(expression, out _));

    private const string NoLicence = """<package><metadata><id>A</id><version>1.0.0</version></metadata></package>""";
    private const string FileLicence = """<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><license type="file">LICENSE</license></metadata></package>""";

    private static readonly LicenceCheck.Reviewed[] Reviewed = [new("A", "1.0.0", "LICENSE", "aa", "BSD-3-Clause", "covers A")];

    [Fact]
    public void APackageWithoutALicenceFails() =>
        Assert.NotNull(LicenceCheck.PackageProblem("A", "1.0.0", NoLicence, _ => null, Reviewed));

    [Fact]
    public void AReviewedLicenceFilePassesOnlyWithItsHash()
    {
        Assert.Null(LicenceCheck.PackageProblem("A", "1.0.0", FileLicence, _ => "aa", Reviewed));
        Assert.NotNull(LicenceCheck.PackageProblem("A", "1.0.0", FileLicence, _ => "bb", Reviewed));
        Assert.NotNull(LicenceCheck.PackageProblem("A", "1.0.1", FileLicence, _ => "aa", Reviewed));
    }

    [Fact]
    public void ForbiddenPackagesFailWhateverTheirLicence() =>
        Assert.NotNull(LicenceCheck.PackageProblem("Avalonia.Controls.TreeDataGrid", "12.0.0",
            """<package><metadata><license type="expression">MIT</license></metadata></package>""", _ => null, []));

    [Fact]
    public void ANoteWithAProcessWordFails() => Assert.Equal(["round"], LicenceCheck.ProcessWordsIn("checked in round 1"));
}

/// <summary>Avalonia's build-time usage reporter is excluded from every UI project, so a plain clone sends nothing.</summary>
public class TelemetryTests
{
    [Theory]
    [InlineData("src/Osmium.Ui")]
    [InlineData("tests/Osmium.Ui.Tests")]
    public void TheUsageReporterIsNotPartOfTheBuild(string project)
    {
        string assets = Path.Combine([LicenceTests.RepoRoot(), .. project.Split('/'), "obj", "project.assets.json"]);
        using var doc = JsonDocument.Parse(File.ReadAllText(assets));
        var included = new List<string>();
        foreach (var target in doc.RootElement.GetProperty("targets").EnumerateObject())
            foreach (var package in target.Value.EnumerateObject().Where(p => p.Name.StartsWith("Avalonia.BuildServices/", StringComparison.Ordinal)))
                foreach (var kind in new[] { "build", "buildTransitive", "buildMultiTargeting", "analyzers" })
                    if (package.Value.TryGetProperty(kind, out var files))
                        included.AddRange(files.EnumerateObject().Select(f => f.Name).Where(f => !f.EndsWith("_._", StringComparison.Ordinal)));
        Assert.Empty(included);
    }
}
