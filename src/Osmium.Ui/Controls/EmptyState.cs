using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>
/// What an empty list shows, centred over it inside its card: a glyph in Muted, <see cref="Title"/> in CardHeading,
/// <see cref="Hint"/> in Body Muted (wraps), and an optional ghost action (<see cref="ActionText"/>, raising
/// <see cref="ActionClick"/>). <see cref="Highlight"/> (while files are dragged over) draws a 2-DIP dashed AccentInk
/// border and shows <see cref="HighlightTitle"/> instead ("Release to add"). The list hides it as soon as it has rows.
/// </summary>
public sealed class EmptyState : Border
{
    public static readonly StyledProperty<string?> GlyphProperty = AvaloniaProperty.Register<EmptyState, string?>(nameof(Glyph), "Folder");
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<EmptyState, string?>(nameof(Title));
    public static readonly StyledProperty<string?> HintProperty = AvaloniaProperty.Register<EmptyState, string?>(nameof(Hint));
    public static readonly StyledProperty<string?> ActionTextProperty = AvaloniaProperty.Register<EmptyState, string?>(nameof(ActionText));
    public static readonly StyledProperty<bool> HighlightProperty = AvaloniaProperty.Register<EmptyState, bool>(nameof(Highlight));
    public static readonly StyledProperty<string?> HighlightTitleProperty = AvaloniaProperty.Register<EmptyState, string?>(nameof(HighlightTitle));

    private readonly Icon _glyph = new() { Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _title = new() { Classes = { "heading" }, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _hint = new() { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Button _action = new() { HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false, Margin = new Thickness(0, 4, 0, 0) };

    private readonly DashedFrame _frame = new() { IsVisible = false };

    public EmptyState()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Background = Brushes.Transparent;
        _action.Click += (_, _) => ActionClick?.Invoke(this, EventArgs.Empty);
        Padding = new Thickness(0);
        Child = new Panel
        {
            Children =
            {
                _frame,
                new StackPanel
                {
                    Spacing = 8, Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center, Children = { _glyph, _title, _hint, _action },
                },
            },
        };
        _glyph.Bind(Icon.ForegroundProperty, this.GetResourceObservable(Tokens.Muted));
        Update();
    }

    public string? Glyph { get => GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Hint { get => GetValue(HintProperty); set => SetValue(HintProperty, value); }
    public string? ActionText { get => GetValue(ActionTextProperty); set => SetValue(ActionTextProperty, value); }
    public bool Highlight { get => GetValue(HighlightProperty); set => SetValue(HighlightProperty, value); }
    public string? HighlightTitle { get => GetValue(HighlightTitleProperty); set => SetValue(HighlightTitleProperty, value); }

    /// <summary>The title shown now (the highlight's while files are dragged over).</summary>
    public string? ShownTitle => _title.Text;

    public event EventHandler? ActionClick;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GlyphProperty || change.Property == TitleProperty || change.Property == HintProperty
            || change.Property == ActionTextProperty || change.Property == HighlightProperty || change.Property == HighlightTitleProperty)
            Update();
    }

    private void Update()
    {
        _glyph.Kind = Glyph;
        _title.Text = Highlight && HighlightTitle is not null ? HighlightTitle : Title;
        _hint.Text = Hint;
        _hint.IsVisible = !Highlight && !string.IsNullOrEmpty(Hint);
        _action.Content = ActionText;
        _action.IsVisible = !Highlight && !string.IsNullOrEmpty(ActionText);
        AutomationProperties.SetName(this, _title.Text ?? "");
        AutomationProperties.SetHelpText(this, _hint.IsVisible ? Hint ?? "" : "");
        _frame.IsVisible = Highlight;
    }
}

/// <summary>The highlight's 2-DIP dashed AccentInk frame (radius 10).</summary>
internal sealed class DashedFrame : Control
{
    public override void Render(DrawingContext context)
    {
        if (!this.TryFindResource(Tokens.AccentInk, ActualThemeVariant, out var ink) || ink is not IBrush brush) return;
        var pen = new Pen(brush, 2, new DashStyle([3, 2], 0));
        context.DrawRectangle(null, pen, new RoundedRect(new Rect(Bounds.Size).Deflate(1), new CornerRadius(10)));
    }
}
