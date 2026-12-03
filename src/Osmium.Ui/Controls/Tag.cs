using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>A tag's kind: its text and border colour. The word carries the meaning, never the colour alone.</summary>
public enum TagKind { Neutral, Accent, Warning, Danger, Success }

/// <summary>A small label in Martian Mono capitals with a 1-DIP border in the text colour and a pill radius (site
/// <c>.tag</c>). Its automation name is its text.</summary>
public sealed class Tag : Border
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<Tag, string?>(nameof(Text));
    public static readonly StyledProperty<TagKind> KindProperty = AvaloniaProperty.Register<Tag, TagKind>(nameof(Kind));

    private readonly TextBlock _text = new() { Classes = { "spec" }, VerticalAlignment = VerticalAlignment.Center };

    public Tag()
    {
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(999);
        Padding = new Thickness(8, 2);
        HorizontalAlignment = HorizontalAlignment.Left;
        Child = _text;
        Update();
    }

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public TagKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }

    /// <summary>The token a kind is drawn in.</summary>
    public static string TokenOf(TagKind kind) => kind switch
    {
        TagKind.Accent => Tokens.AccentInk,
        TagKind.Warning => Tokens.WarningText,
        TagKind.Danger => Tokens.Danger,
        TagKind.Success => Tokens.SuccessText,
        _ => Tokens.TextSecondary,
    };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty || change.Property == KindProperty) Update();
    }

    private IDisposable? _ink, _border;

    private void Update()
    {
        _text.Text = Text?.ToUpperInvariant();
        AutomationProperties.SetName(this, Text ?? "");
        _ink?.Dispose();
        _border?.Dispose();
        _ink = _text.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(TokenOf(Kind)));
        _border = this.Bind(BorderBrushProperty, this.GetResourceObservable(TokenOf(Kind)));
    }
}
