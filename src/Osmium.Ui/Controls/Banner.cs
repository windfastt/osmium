using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>A banner's kind: its tint, bar and glyph colour.</summary>
public enum BannerKind { Info, Warning, Error, Success }

/// <summary>
/// A callout (site <c>.callout</c>): the kind's colour at about a tenth over Card as background, a 3-DIP bar on the
/// left, a glyph in the kind's colour, the text in Text wrapping, and an optional ghost action button
/// (<see cref="ActionText"/>, raising <see cref="ActionClick"/>). <see cref="Live"/> makes it a live region that screen
/// readers announce (assertive), as the disconnected banner is.
/// </summary>
public sealed class Banner : Border
{
    public static readonly StyledProperty<BannerKind> KindProperty = AvaloniaProperty.Register<Banner, BannerKind>(nameof(Kind));
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<Banner, string?>(nameof(Text));
    public static readonly StyledProperty<string?> ActionTextProperty = AvaloniaProperty.Register<Banner, string?>(nameof(ActionText));
    public static readonly StyledProperty<bool> LiveProperty = AvaloniaProperty.Register<Banner, bool>(nameof(Live));

    private readonly Icon _glyph = new() { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _action = new() { VerticalAlignment = VerticalAlignment.Center, IsVisible = false };

    public Banner()
    {
        BorderThickness = new Thickness(3, 0, 0, 0);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(12, 10);
        var row = new DockPanel { Children = { _glyph, _action, _text } };
        DockPanel.SetDock(_glyph, Dock.Left);
        DockPanel.SetDock(_action, Dock.Right);
        _glyph.Margin = new Thickness(0, 2, 10, 0);
        _action.Margin = new Thickness(12, 0, 0, 0);
        _action.Click += (_, _) => ActionClick?.Invoke(this, EventArgs.Empty);
        Child = row;
        Update();
    }

    public BannerKind Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string? ActionText { get => GetValue(ActionTextProperty); set => SetValue(ActionTextProperty, value); }
    public bool Live { get => GetValue(LiveProperty); set => SetValue(LiveProperty, value); }

    /// <summary>The action button was pressed.</summary>
    public event EventHandler? ActionClick;

    /// <summary>The token a kind is drawn in.</summary>
    public static string TokenOf(BannerKind kind) => kind switch
    {
        BannerKind.Warning => Tokens.WarningText,
        BannerKind.Error => Tokens.Danger,
        BannerKind.Success => Tokens.SuccessText,
        _ => Tokens.AccentInk,
    };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == KindProperty || change.Property == TextProperty || change.Property == ActionTextProperty || change.Property == LiveProperty)
            Update();
    }

    private IDisposable? _bar, _ink;

    private void Update()
    {
        _text.Text = Text;
        _action.Content = ActionText;
        _action.IsVisible = !string.IsNullOrEmpty(ActionText);
        _glyph.Kind = Kind switch { BannerKind.Error => "Error", BannerKind.Success => "Check", BannerKind.Warning => "Warning", _ => "Info" };
        _bar?.Dispose();
        _ink?.Dispose();
        _bar = this.Bind(BorderBrushProperty, this.GetResourceObservable(TokenOf(Kind)));
        _ink = _glyph.Bind(Icon.ForegroundProperty, this.GetResourceObservable(TokenOf(Kind)));
        Background = new SolidColorBrush(Tokens.ColorOf(TokenOf(Kind), dark: false), 0.1);
        AutomationProperties.SetName(this, Text ?? "");
        AutomationProperties.SetLiveSetting(this, Live ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Off);
    }
}
