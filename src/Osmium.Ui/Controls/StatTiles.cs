using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Metadata;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>
/// One stat tile: <see cref="Value"/> large (Number for fixed values; <see cref="Updating"/> switches to Body tabular
/// SemiBold for values that change), <see cref="Label"/> in TextSecondary, an optional <see cref="Caption"/> in Muted
/// and an optional 8-DIP <see cref="Bar"/> (Mark on Sunk, a fraction from 0 to 1). Its automation name reads label and
/// value.
/// </summary>
public sealed class StatTile : StackPanel
{
    public static readonly StyledProperty<string?> ValueProperty = AvaloniaProperty.Register<StatTile, string?>(nameof(Value));
    public static readonly StyledProperty<string?> LabelProperty = AvaloniaProperty.Register<StatTile, string?>(nameof(Label));
    public static readonly StyledProperty<string?> CaptionProperty = AvaloniaProperty.Register<StatTile, string?>(nameof(Caption));
    public static readonly StyledProperty<double?> BarProperty = AvaloniaProperty.Register<StatTile, double?>(nameof(Bar));
    public static readonly StyledProperty<bool> UpdatingProperty = AvaloniaProperty.Register<StatTile, bool>(nameof(Updating));

    private readonly TextBlock _value = new() { FontSize = 28, FontWeight = Avalonia.Media.FontWeight.SemiBold };
    private readonly TextBlock _label = new();
    private readonly TextBlock _caption = new() { Classes = { "caption" } };
    private readonly Meter _bar = new() { Margin = new Thickness(0, 6, 0, 0) };

    public StatTile()
    {
        Orientation = Orientation.Vertical;
        Margin = new Thickness(16, 12);
        Children.AddRange([_value, _label, _caption, _bar]);
        Update();
    }

    public string? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string? Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string? Caption { get => GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }
    public double? Bar { get => GetValue(BarProperty); set => SetValue(BarProperty, value); }
    public bool Updating { get => GetValue(UpdatingProperty); set => SetValue(UpdatingProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == LabelProperty || change.Property == CaptionProperty
            || change.Property == BarProperty || change.Property == UpdatingProperty)
            Update();
    }

    private void Update()
    {
        _value.Text = Value;
        _label.Text = Label;
        _caption.Text = Caption;
        _caption.IsVisible = !string.IsNullOrEmpty(Caption);
        _bar.IsVisible = Bar is not null;
        _bar.Value = Bar;
        AutomationProperties.SetName(this, $"{Label}: {Value}");
    }
}

/// <summary>A row of <see cref="StatTile"/>s with 1-DIP Line dividers inside one rounded border; wraps to two rows when
/// narrow.</summary>
public sealed class StatTiles : Border
{
    private readonly WrapPanel _panel = new() { Orientation = Orientation.Horizontal };

    public StatTiles()
    {
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(10);
        Child = _panel;
        Tiles.CollectionChanged += (_, _) =>
        {
            _panel.Children.Clear();
            _panel.Children.AddRange(Tiles);
        };
        this.Bind(BorderBrushProperty, this.GetResourceObservable(Tokens.Line));
        this.Bind(BackgroundProperty, this.GetResourceObservable(Tokens.Card));
    }

    /// <summary>The tiles, left to right.</summary>
    [Content]
    public AvaloniaList<StatTile> Tiles { get; } = [];
}
