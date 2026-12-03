using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Ui.Controls;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Pages.Parts;

/// <summary>Small building blocks the Settings, Lab, Rules and Cluster pages share, all from the kit's styles.</summary>
internal static class PageParts
{
    /// <summary>A ghost button (the default look); <paramref name="primary"/> makes it the page's one primary action.</summary>
    public static Button Button(string text, Action click, bool primary = false, string? name = null)
    {
        var b = new Button { Content = text };
        if (primary) b.Classes.AddRange(["primary", "large"]);
        if (name is not null) AutomationProperties.SetName(b, name);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Controls in a row, 8 DIPs apart, wrapping when narrow.</summary>
    public static WrapPanel Row(params Control[] controls)
    {
        var p = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        foreach (var c in controls)
        {
            c.VerticalAlignment = VerticalAlignment.Center;
            p.Children.Add(c);
        }
        return p;
    }

    /// <summary>A label for the control beside it (Body, TextSecondary), named for screen readers through the control.</summary>
    public static TextBlock Label(string text, Control forControl)
    {
        var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        t.Bind(TextBlock.ForegroundProperty, t.GetResourceObservable(Tokens.TextSecondary));
        AutomationProperties.SetName(forControl, text);
        AutomationProperties.SetLabeledBy(forControl, t);
        return t;
    }

    /// <summary>A muted line that wraps (hints, status).</summary>
    public static TextBlock Caption(string text = "") =>
        new() { Text = text, Classes = { "caption" }, TextWrapping = TextWrapping.Wrap };

    /// <summary>A card with a heading and content.</summary>
    public static Card Card(string heading, Control content, Control? headerContent = null) =>
        new() { Header = heading, Content = content, HeaderContent = headerContent };

    /// <summary>A dot in a state's colour plus its word: the word carries the meaning.</summary>
    public static StackPanel Dot(string word, string token, out TextBlock text, out Ellipse dot)
    {
        dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        dot.Bind(Shape.FillProperty, dot.GetResourceObservable(token));
        text = new TextBlock { Text = word, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { dot, text } };
        AutomationProperties.SetName(p, word);
        return p;
    }

    /// <summary>The page's frame: padding, the header on top, the body below.</summary>
    public static DockPanel Frame(PageHeader header, Control body)
    {
        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 16) };
        header.Margin = new Thickness(0, 0, 0, 16);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(body);
        return root;
    }

    /// <summary>A vertical scroll area for a page body whose content is taller than the window.</summary>
    public static ScrollViewer Scroll(Control content) =>
        new() { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
}
