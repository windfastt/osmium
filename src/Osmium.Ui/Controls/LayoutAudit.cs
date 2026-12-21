using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Osmium.Desktop.Theming;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>On a page or dialog: every <see cref="LayoutAudit"/> finding fails (the self-test and the headless tests
/// check it). Every dialog the kit owns carries it.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class LayoutStrictAttribute : Attribute;

/// <summary>
/// Checks a laid-out visual tree and reports, one line per finding with the element's path:
/// (a) visible elements whose bounds pass their parent's, outside scroll viewers and virtualised panels;
/// (b) text that is cut (trimmed or overflowing its arranged width);
/// (c) focusable or interactive elements without an automation name and without text;
/// (d) brand-font text with characters the bundled face lacks;
/// (e) hit targets smaller than 24 × 24 DIPs;
/// (f) text drawn in a colour pair that is not one of the declared token pairs (<see cref="ColorTokens.Pairs"/>).
/// </summary>
internal static class LayoutAudit
{
    private const double Tolerance = 0.5;

    /// <summary>The findings for <paramref name="root"/> after layout; empty when clean.</summary>
    public static IReadOnlyList<string> Run(Visual root)
    {
        var findings = new List<string>();
        foreach (var c in root.GetSelfAndVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0))
        {
            Clip(c, findings);
            if (c is TextBlock tb) Text(tb, findings);
            Names(c, findings);
            HitTarget(c, findings);
        }
        return findings;
    }

    /// <summary>Whether <paramref name="type"/> asks for findings to fail.</summary>
    public static bool IsStrict(Type type) => type.GetCustomAttributes(typeof(LayoutStrictAttribute), false).Length > 0;

    private static string PathOf(Visual v) =>
        string.Join(" > ", v.GetSelfAndVisualAncestors().Reverse().OfType<Control>()
            .Select(c => c.Name is { Length: > 0 } n ? $"{c.GetType().Name}#{n}" : c.GetType().Name));

    // (a)
    private static void Clip(Control c, List<string> findings)
    {
        if (c.GetVisualParent() is not Control parent || c is PopupRoot) return;
        if (c.GetVisualAncestors().Any(a => a is ScrollContentPresenter or VirtualizingPanel or ItemsPresenter or Viewbox)) return;
        if (parent.GetType().Name == "ViewboxContainer") return; // a Viewbox scales its child into its own bounds
        var b = c.Bounds;
        if (b.X < -Tolerance || b.Y < -Tolerance || b.Right > parent.Bounds.Width + Tolerance || b.Bottom > parent.Bounds.Height + Tolerance)
            if (parent.ClipToBounds || parent is Border { CornerRadius: { TopLeft: > 0 } })
                findings.Add(string.Create(CultureInfo.InvariantCulture,
                    $"(a) passes its parent's bounds ({b.Width:0.#}×{b.Height:0.#} at {b.X:0.#},{b.Y:0.#} in {parent.Bounds.Width:0.#}×{parent.Bounds.Height:0.#}): {PathOf(c)}"));
    }

    // (b), (d), (f)
    private static void Text(TextBlock tb, List<string> findings)
    {
        if (string.IsNullOrEmpty(tb.Text)) return;
        var layout = tb.TextLayout;
        // Trimming is a design where the full text stays reachable: a list cell (its row's name and the cell's automation
        // name hold it) or text with a tooltip. Trailing spaces of a wrapped line are not drawn, so they do not count.
        bool fullTextReachable = tb.TextTrimming != TextTrimming.None
            && (ToolTip.GetTip(tb) is not null || tb.GetVisualAncestors().Any(a => a is IListRow) || tb is MiddleEllipsis);
        if ((layout.TextLines.Any(l => l.HasCollapsed) && !fullTextReachable) || layout.TextLines.Any(l => l.HasOverflowed)
            || layout.Width > tb.Bounds.Width + 1)
            findings.Add($"(b) text is cut: \"{Short(tb.Text)}\": {PathOf(tb)}");
        if (FontManager.Current.TryGetGlyphTypeface(new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight), out var glyphs)
            && TypeScale.BundledFiles.Any(b => b.Family == glyphs.FamilyName))
        {
            var missing = tb.Text.EnumerateRunes().Where(r => !char.IsWhiteSpace((char)Math.Min(r.Value, 0xFFFF))
                && !glyphs.CharacterToGlyphMap.ContainsGlyph(r.Value)).Select(r => r.ToString()).Distinct().ToList();
            if (missing.Count > 0) findings.Add($"(d) the brand face lacks {string.Join("", missing)} in \"{Short(tb.Text)}\": {PathOf(tb)}");
        }
        if (tb.Foreground is ISolidColorBrush fg && BackgroundOf(tb) is { } bg && tb.ActualThemeVariant != Tokens.HighContrast)
        {
            bool dark = tb.ActualThemeVariant == ThemeVariant.Dark;
            var fore = TokensOf(fg.Color, dark);
            var back = TokensOf(bg, dark);
            if (fore.Count > 0 && back.Count > 0 && !ColorTokens.Pairs.Any(p => fore.Contains(p.Foreground) && back.Contains(p.Background)))
                findings.Add($"(f) {string.Join("/", fore)} on {string.Join("/", back)} is not a declared pair: \"{Short(tb.Text)}\": {PathOf(tb)}");
        }
    }

    private static Color? BackgroundOf(Visual v)
    {
        foreach (var a in v.GetVisualAncestors())
        {
            IBrush? b = a switch { Border border => border.Background, Panel panel => panel.Background, TemplatedControl t => t.Background, _ => null };
            if (b is ISolidColorBrush { Color.A: 255 } solid && b.Opacity >= 1) return solid.Color;
        }
        return null;
    }

    /// <summary>Every token with this colour in the theme (several tokens can share one: Card and AccentText in light).</summary>
    private static List<ColorToken> TokensOf(Color c, bool dark) =>
        Enum.GetValues<ColorToken>().Where(t => Tokens.ColorOf(t, dark) == c).ToList();

    private static string Short(string s) => s.Length <= 40 ? s : s[..39] + "…";

    // (c)
    private static void Names(Control c, List<string> findings)
    {
        bool interactive = c is Button or ToggleButton or TextBox or ComboBox or Slider or ListBoxItem or TreeViewItem;
        if (!interactive && !(c.Focusable && c.IsTabStop && c is not ScrollViewer and not ListBox and not TreeView and not Window)) return;
        if (!string.IsNullOrEmpty(AutomationProperties.GetName(c))) return;
        if (c is ContentControl { Content: string { Length: > 0 } }) return;
        if (c is TextBox) { if (!string.IsNullOrEmpty(AutomationProperties.GetLabeledBy(c)?.ToString())) return; }
        if (c.GetLogicalDescendants().OfType<TextBlock>().Any(t => !string.IsNullOrEmpty(t.Text))) return;
        if (c.GetVisualDescendants().OfType<TextBlock>().Any(t => !string.IsNullOrEmpty(t.Text))) return;
        findings.Add($"(c) no automation name and no text: {PathOf(c)}");
    }

    // (e)
    private static void HitTarget(Control c, List<string> findings)
    {
        // Template parts (a scroll bar's arrows, a combo box's toggle) belong to their control's own target.
        if (c is not (Button or ToggleButton or ComboBox) || c.TemplatedParent is not null) return;
        if (c.Bounds.Width < 24 - Tolerance || c.Bounds.Height < 24 - Tolerance)
            findings.Add(string.Create(CultureInfo.InvariantCulture, $"(e) hit target {c.Bounds.Width:0.#}×{c.Bounds.Height:0.#} is below 24×24: {PathOf(c)}"));
    }
}

/// <summary>A row of the kit's list: its cells trim with an ellipsis by design (the row's and the cell's automation names
/// hold the full text).</summary>
internal interface IListRow;
