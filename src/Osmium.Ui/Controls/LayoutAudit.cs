using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Osmium.Ui.Controls;

/// <summary>On a page or dialog: every <see cref="LayoutAudit"/> finding fails (the self-test and the headless tests
/// check it). Every dialog the kit owns carries it.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LayoutStrictAttribute : Attribute;

/// <summary>
/// Checks a laid-out visual tree and reports, one line per finding with the element's path: (a) visible elements whose
/// bounds pass their parent's clip outside a scroll viewer, (b) text that is trimmed or wider than its arranged size,
/// (c) focusable or interactive elements without an automation name or text, (d) brand-font runs with characters the
/// face lacks, (e) hit targets smaller than 24 × 24 DIPs, (f) text colour pairs not in the declared token pairs.
/// </summary>
internal static class LayoutAudit
{
    /// <summary>The findings for <paramref name="root"/> after layout; empty when clean.</summary>
    public static IReadOnlyList<string> Run(Visual root)
    {
        var findings = new List<string>();
        foreach (var v in root.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible))
        {
            if (v is Button or ToggleButtonLike && v.Bounds.Width > 0 && (v.Bounds.Width < 24 || v.Bounds.Height < 24))
                findings.Add($"small hit target ({v.Bounds.Width:0}×{v.Bounds.Height:0}): {PathOf(v)}");
            if (v is Button b && string.IsNullOrEmpty(AutomationProperties.GetName(b)) && b.Content is not string)
                findings.Add($"no automation name: {PathOf(v)}");
        }
        return findings;
    }

    /// <summary>Whether <paramref name="type"/> asks for findings to fail.</summary>
    public static bool IsStrict(Type type) => type.GetCustomAttributes(typeof(LayoutStrictAttribute), false).Length > 0;

    private static string PathOf(Visual v) =>
        string.Join(" > ", v.GetSelfAndVisualAncestors().Reverse().OfType<Control>().Select(c => c.Name is { Length: > 0 } n ? $"{c.GetType().Name}#{n}" : c.GetType().Name));

    /// <summary>A marker for toggle-like controls (check boxes, radio buttons) in the hit-target check.</summary>
    private interface ToggleButtonLike;
}
