using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Osmium.Desktop.Theming;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>A banner's kind: its tint, bar and glyph colour.</summary>
public enum BannerKind { Info, Warning, Error, Success }

/// <summary>
/// A callout (site <c>.callout</c>): the kind's colour at a tenth over Card as background, a 3-DIP bar on the left, a
/// glyph in the kind's colour, the text in Text wrapping, and an optional ghost action button (<see cref="ActionText"/>,
/// raising <see cref="ActionClick"/>). <see cref="Live"/> makes it a live region that screen readers announce
/// (assertive), as the disconnected banner is. The word carries the meaning; the colour only repeats it.
/// </summary>
public sealed class Banner : Border
{
    public static readonly StyledProperty<BannerKind> KindProperty = AvaloniaProperty.Register<Banner, BannerKind>(nameof(Kind));
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<Banner, string?>(nameof(Text));
    public static readonly StyledProperty<string?> ActionTextProperty = AvaloniaProperty.Register<Banner, string?>(nameof(ActionText));
    public static readonly StyledProperty<string?> SecondActionTextProperty = AvaloniaProperty.Register<Banner, string?>(nameof(SecondActionText));
    public static readonly StyledProperty<bool> LiveProperty = AvaloniaProperty.Register<Banner, bool>(nameof(Live));

    /// <summary>How much of the kind's colour lies over Card.</summary>
    public const double TintOpacity = 0.10;

    private readonly Icon _glyph = new() { VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _action = new() { VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly DockPanel _row;
    private Button? _second; // created when a second action is first given, so a banner with one action has one button

    public Banner()
    {
        BorderThickness = new Thickness(3, 0, 0, 0);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(12, 10);
        var row = _row = new DockPanel { Children = { _glyph, _action, _text } };
        DockPanel.SetDock(_glyph, Dock.Left);
        DockPanel.SetDock(_action, Dock.Right);
        _glyph.Margin = new Thickness(0, 2, 10, 0);
        _action.Margin = new Thickness(12, 0, 0, 0);
        _action.Click += (_, _) => ActionClick?.Invoke(this, EventArgs.Empty);
        _text.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(Tokens.Text));
        Child = row;
        ActualThemeVariantChanged += (_, _) => Update();
        Update();
    }

    public BannerKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? ActionText { get => GetValue(ActionTextProperty); set => SetValue(ActionTextProperty, value); }
    public bool Live { get => GetValue(LiveProperty); set => SetValue(LiveProperty, value); }

    /// <summary>An optional second action ("Show…"), left of the first; null shows none.</summary>
    public string? SecondActionText { get => GetValue(SecondActionTextProperty); set => SetValue(SecondActionTextProperty, value); }

    /// <summary>The second action button was pressed.</summary>
    public event EventHandler? SecondActionClick;

    /// <summary>The action button was pressed.</summary>
    public event EventHandler? ActionClick;

    /// <summary>The token a kind is drawn in.</summary>
    public static ColorToken TokenOf(BannerKind kind) => kind switch
    {
        BannerKind.Warning => ColorToken.WarningText,
        BannerKind.Error => ColorToken.Danger,
        BannerKind.Success => ColorToken.SuccessText,
        _ => ColorToken.AccentInk,
    };

    /// <summary>The banner's background: the kind's colour at <see cref="TintOpacity"/> over Card (solid, so contrast can
    /// be checked). In high contrast, the window colour.</summary>
    public static Color Tint(BannerKind kind, ThemeVariant theme)
    {
        if (theme == Tokens.HighContrast) return Tokens.HighContrastColorOf(ColorToken.Card);
        bool dark = theme == ThemeVariant.Dark;
        Color card = Tokens.ColorOf(ColorToken.Card, dark), ink = Tokens.ColorOf(TokenOf(kind), dark);
        byte Mix(byte a, byte b) => (byte)Math.Round(a * (1 - TintOpacity) + b * TintOpacity);
        return Color.FromRgb(Mix(card.R, ink.R), Mix(card.G, ink.G), Mix(card.B, ink.B));
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == KindProperty || change.Property == TextProperty || change.Property == ActionTextProperty
            || change.Property == SecondActionTextProperty
            || change.Property == LiveProperty)
            Update();
    }

    private IDisposable? _bar, _ink;

    private void Update()
    {
        _text.Text = Text;
        _action.Content = ActionText;
        _action.IsVisible = !string.IsNullOrEmpty(ActionText);
        if (_second is null && !string.IsNullOrEmpty(SecondActionText))
        {
            _second = new Button { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            _second.Click += (_, _) => SecondActionClick?.Invoke(this, EventArgs.Empty);
            DockPanel.SetDock(_second, Dock.Right);
            _row.Children.Insert(2, _second); // left of the first action
        }
        if (_second is not null)
        {
            _second.Content = SecondActionText;
            _second.IsVisible = !string.IsNullOrEmpty(SecondActionText);
        }
        _glyph.Kind = Kind switch { BannerKind.Error => "Error", BannerKind.Success => "Check", BannerKind.Warning => "Warning", _ => "Info" };
        _bar?.Dispose();
        _ink?.Dispose();
        string token = TokenOf(Kind).ToString();
        _bar = this.Bind(BorderBrushProperty, this.GetResourceObservable(token));
        _ink = _glyph.Bind(Icon.ForegroundProperty, this.GetResourceObservable(token));
        Background = new SolidColorBrush(Tint(Kind, ActualThemeVariant));
        AutomationProperties.SetName(this, Text ?? "");
        AutomationProperties.SetLiveSetting(this, Live ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Off);
    }
}
