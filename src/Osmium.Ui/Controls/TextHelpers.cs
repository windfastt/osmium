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
        string tail = full[cut..];
        for (int keep = cut - 1; keep > 0; keep--)
        {
            string candidate = full[..keep] + "…" + tail;
            if (Measure(candidate) <= width) return candidate;
        }
        return "…" + tail;
    }

    private double Measure(string text) =>
        new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily, FontStyle, FontWeight), FontSize, null).Width;
}
