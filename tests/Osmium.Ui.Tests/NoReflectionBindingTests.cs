namespace Osmium.Ui.Tests;

/// <summary>
/// A native build keeps only what the compiler can see: no binding made by name, no member-path column, no reflection
/// binding, in the window's and the tray's sources.
/// </summary>
public class NoReflectionBindingTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Osmium.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("The repository root was not found.");
    }

    [Fact]
    public void NoSourceUsesAReflectionBinding()
    {
        string root = RepoRoot();
        var findings = new List<string>();
        foreach (var project in new[] { "Osmium.Ui", "Osmium.Tray" })
        {
            var dir = Path.Combine(root, "src", project);
            foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)
                         .Where(f => f.EndsWith(".axaml", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
                         .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                                     && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            {
                string text = File.ReadAllText(file);
                foreach (var bad in new[] { "ReflectionBinding", "new Binding(", "x:CompileBindings=\"False\"", "DisplayMemberBinding", "SortMemberPath" })
                    if (text.Contains(bad, StringComparison.Ordinal)) findings.Add($"{Path.GetRelativePath(root, file)}: {bad}");
            }
        }
        Assert.Empty(findings);
    }
}
