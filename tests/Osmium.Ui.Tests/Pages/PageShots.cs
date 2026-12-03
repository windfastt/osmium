using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Tests.Pages;

/// <summary>Opens the main window on a page at a size, theme and scaling, saves the render and checks the layout.</summary>
internal static class PageShots
{
    /// <summary>A host with no tray behind it.</summary>
    public static HostLink Host => HostLink.Offline();

    public static readonly (double Width, double Height, string Suffix)[] Sizes = [(1040, 760, ""), (900, 600, "-narrow")];

    public static MainWindow Open(string page, double width = 1040, double height = 760, string theme = "light", double scale = 1.0, HostLink? host = null)
    {
        var w = new MainWindow(host ?? HostLink.Offline()) { Width = width, Height = height, RequestedThemeVariant = Render.Variant(theme) };
        Render.Show(w, scale);
        w.Navigate(page);
        Pump();
        return w;
    }

    public static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Saves the render and asserts that the layout audit finds nothing.</summary>
    public static void ShootClean(Window w, string id)
    {
        Pump();
        Render.Shoot(w, id);
        var findings = Audit(w);
        Assert.True(findings.Count == 0, id + ":\n" + string.Join("\n", findings));
    }

    /// <summary>
    /// The layout audit's findings, less two kinds it reports though nothing is lost: wrapped text whose only overflow
    /// is the space at the end of a wrapped line (the text layout counts it in its widest line's width, though nothing
    /// is drawn there), and a list cell that ends with an ellipsis (the list's own cells do; the row's automation name
    /// and the copied text carry the whole value).
    /// </summary>
    public static IReadOnlyList<string> Audit(Window w)
    {
        static string Finding(TextBlock t) => $"(b) text is cut: \"{(t.Text!.Length <= 40 ? t.Text : t.Text[..39] + "…")}\"";
        var allowed = w.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
            .Where(t => (t.TextWrapping != Avalonia.Media.TextWrapping.NoWrap && t.TextLayout.TextLines.Count > 1
                         && !t.TextLayout.TextLines.Any(l => l.HasCollapsed || l.HasOverflowed) && t.TextLayout.Width <= t.Bounds.Width + 1)
                        || (t.TextTrimming != Avalonia.Media.TextTrimming.None && t.GetVisualAncestors().OfType<OsmiumList>().Any()))
            .Select(Finding)
            .ToHashSet(StringComparer.Ordinal);
        return LayoutAudit.Run(w).Where(f => !allowed.Any(s => f.StartsWith(s, StringComparison.Ordinal))).ToList();
    }

    /// <summary>Waits for <paramref name="done"/>, running the UI thread's work.</summary>
    public static async Task Until(Func<bool> done, int ms = 5000)
    {
        for (int i = 0; i < ms / 10 && !done(); i++) { await Task.Delay(10); Pump(); }
        Assert.True(done());
    }
}
