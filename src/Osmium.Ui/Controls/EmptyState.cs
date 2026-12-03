using Avalonia;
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

    private readonly Icon _glyph = new() { Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _title = new() { Classes = { "heading" }, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center };
    private readonly TextBlock _hint = new() { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 420 };
    private readonly Button _action = new() { HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false };

    public EmptyState()
    {
        Padding = new Thickness(24);
        CornerRadius = new CornerRadius(10);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        _action.Click += (_, _) => ActionClick?.Invoke(this, EventArgs.Empty);
        Child = new StackPanel
        {
            Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children = { _glyph, _title, _hint, _action },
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

    public event EventHandler? ActionClick;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BorderBrushProperty && change.Property != BorderThicknessProperty && change.Property.OwnerType == typeof(EmptyState)) Update();
    }

    private IDisposable? _border;

    private void Update()
    {
        _glyph.Kind = Glyph;
        _title.Text = Highlight && HighlightTitle is not null ? HighlightTitle : Title;
        _hint.Text = Hint;
        _hint.IsVisible = !Highlight && !string.IsNullOrEmpty(Hint);
        _action.Content = ActionText;
        _action.IsVisible = !Highlight && !string.IsNullOrEmpty(ActionText);
        _border?.Dispose();
        BorderThickness = new Thickness(Highlight ? 2 : 0);
        _border = Highlight ? this.Bind(BorderBrushProperty, this.GetResourceObservable(Tokens.AccentInk)) : null;
    }
}
