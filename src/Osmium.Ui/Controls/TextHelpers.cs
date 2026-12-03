using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace Osmium.Ui.Controls;

/// <summary>
/// A path or name that keeps its start and its file name when it does not fit ("C:\Users\…\report.osa"), measured with
/// the actual font; the full text is in the tooltip and the automation name. User text (UserText role).
/// </summary>
public sealed class MiddleEllipsis : TextBlock
{
    public static readonly StyledProperty<string?> FullTextProperty = AvaloniaProperty.Register<MiddleEllipsis, string?>(nameof(FullText));

    public MiddleEllipsis()
    {
        Classes.Add("user");
        TextWrapping = TextWrapping.NoWrap;
    }

    /// <summary>The whole text; <see cref="TextBlock.Text"/> is what fits.</summary>
    public string? FullText { get => GetValue(FullTextProperty); set => SetValue(FullTextProperty, value); }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != FullTextProperty) return;
        Text = FullText;
        ToolTip.SetTip(this, FullText);
        AutomationProperties.SetName(this, FullText ?? "");
        InvalidateMeasure();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (FullText is { Length: > 3 } full && double.IsFinite(finalSize.Width))
        {
            Text = Fit(full, finalSize.Width);
        }
        return base.ArrangeOverride(finalSize);
    }

    private string Fit(string full, double width)
    {
        if (Measure(full) <= width) return full;
        int cut = Math.Max(full.LastIndexOfAny(['\\', '/']), full.Length / 2);
        if (char.IsLowSurrogate(full[cut])) cut++; // never half a surrogate pair on either side of the "…"
        string tail = full[cut..];
        for (int keep = cut - 1; keep > 0; keep--)
        {
            if (char.IsHighSurrogate(full[keep - 1])) continue;
            string candidate = full[..keep] + "…" + tail;
            if (Measure(candidate) <= width) return candidate;
        }
        return "…" + tail;
    }

    private double Measure(string text) =>
        new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily, FontStyle, FontWeight), FontSize, null).Width;
}

/// <summary>How paths wrap when they are shown whole (a message dialog's path line).</summary>
public static class PathText
{
    /// <summary>The zero-width space: a break opportunity that shows nothing.</summary>
    public const char Break = '\u200B';

    /// <summary>The word joiner: no break here (after a space or a hyphen inside a name).</summary>
    public const char Join = '\u2060';

    /// <summary>
    /// <paramref name="path"/> for display, wrapping only after a separator: a break opportunity after each <c>\</c> and
    /// <c>/</c>, none inside a name (no break after its spaces and hyphens), none between a drive and its first
    /// separator ("C:\" stays together) and none inside the leading run of a network path ("\\server"). The path itself
    /// (copied, read aloud) never carries these characters; <see cref="Plain"/> removes them.
    /// </summary>
    public static string Breakable(string path)
    {
        var sb = new System.Text.StringBuilder(path.Length + path.Length / 4);
        bool leading = true;
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            sb.Append(c);
            bool separator = c is '\\' or '/';
            leading &= separator;
            if (i + 1 == path.Length) break;
            bool nextIsSeparator = path[i + 1] is '\\' or '/';
            if (separator && !nextIsSeparator && !leading) sb.Append(Break);
            else if (c is ' ' or '-' or '\u2010' or '\t') sb.Append(Join);
        }
        return sb.ToString();
    }

    /// <summary>The path a display string from <see cref="Breakable"/> shows.</summary>
    public static string Plain(string display) => display.Replace(Break.ToString(), "", StringComparison.Ordinal).Replace(Join.ToString(), "", StringComparison.Ordinal);
}
