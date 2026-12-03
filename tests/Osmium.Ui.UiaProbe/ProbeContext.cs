namespace Osmium.Ui.UiaProbe;

/// <summary>An element of the automation tree as the probe sees it: its name, control type, patterns and children.</summary>
public sealed record ProbeElement(string Name, string ControlType, IReadOnlyList<string> Patterns, IReadOnlyList<ProbeElement> Children)
{
    /// <summary>This element and every element below it, depth first.</summary>
    public IEnumerable<ProbeElement> DescendantsAndSelf() => Children.SelectMany(c => c.DescendantsAndSelf()).Prepend(this);
}

/// <summary>
/// What a page's scenario gets: the window's automation tree (<see cref="Root"/>), lookups, expectations that fail the
/// run with a message, and the printed tree. The probe starts the app isolated (its own pipes and data
/// folder), so a scenario never reaches the user's Osmium.
/// </summary>
public sealed class ProbeContext(ProbeElement root, TextWriter output)
{
    private readonly List<string> _failures = [];

    public ProbeElement Root { get; } = root;

    /// <summary>The failed expectations so far.</summary>
    public IReadOnlyList<string> Failures => _failures;

    /// <summary>The first element with <paramref name="name"/> and <paramref name="controlType"/>, or null.</summary>
    public ProbeElement? Find(string name, string controlType) =>
        Root.DescendantsAndSelf().FirstOrDefault(e => e.Name == name && e.ControlType == controlType);

    /// <summary>Records a failure with <paramref name="what"/> when <paramref name="condition"/> is false.</summary>
    public void Expect(bool condition, string what)
    {
        if (!condition) _failures.Add(what);
        output.WriteLine((condition ? "ok    " : "FAIL  ") + what);
    }

    /// <summary>Prints the tree, one element per line, indented by depth.</summary>
    public void Print() => Print(Root, 0);

    private void Print(ProbeElement e, int depth)
    {
        output.WriteLine($"{new string(' ', depth * 2)}{e.ControlType} '{e.Name}'{(e.Patterns.Count > 0 ? " [" + string.Join(", ", e.Patterns) + "]" : "")}");
        foreach (var c in e.Children) Print(c, depth + 1);
    }
}

/// <summary>The probe's run: the shell and kit checks, then each page's scenario.</summary>
public static partial class Probe
{
    /// <summary>The Archives page's scenario.</summary>
    static partial void ArchivesScenario(ProbeContext ctx);
    /// <summary>The Compress page's scenario.</summary>
    static partial void CompressScenario(ProbeContext ctx);
    /// <summary>The other pages' scenarios.</summary>
    static partial void PagesScenario(ProbeContext ctx);

    /// <summary>Does nothing yet; the walk of the published app comes with the accessibility checks.</summary>
    public static int Main(string[] args)
    {
        _ = args;
        return 0;
    }

    /// <summary>Runs the page scenarios on <paramref name="ctx"/>.</summary>
    internal static void RunScenarios(ProbeContext ctx)
    {
        ArchivesScenario(ctx);
        CompressScenario(ctx);
        PagesScenario(ctx);
    }
}
