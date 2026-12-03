using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Metadata;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>
/// One stat tile (site <c>.st</c>): <see cref="Value"/> large (Number for values that stay; <see cref="Updating"/>
/// switches to Body tabular SemiBold for values that change), <see cref="Label"/> in TextSecondary, an optional
/// <see cref="Caption"/> in Muted and an optional 8-DIP <see cref="Bar"/> (Mark on Sunk, a fraction from 0 to 1). Its
/// automation name reads label and value.
/// </summary>
public sealed class StatTile : Border
{
    public static readonly StyledProperty<string?> ValueProperty = AvaloniaProperty.Register<StatTile, string?>(nameof(Value));
    public static readonly StyledProperty<string?> LabelProperty = AvaloniaProperty.Register<StatTile, string?>(nameof(Label));
    public static readonly StyledProperty<string?> CaptionProperty = AvaloniaProperty.Register<StatTile, string?>(nameof(Caption));
    public static readonly StyledProperty<double?> BarProperty = AvaloniaProperty.Register<StatTile, double?>(nameof(Bar));
    public static readonly StyledProperty<bool> UpdatingProperty = AvaloniaProperty.Register<StatTile, bool>(nameof(Updating));

    private readonly TextBlock _value = new() { Classes = { "number" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _label = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _caption = new() { Classes = { "caption" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Meter _bar = new() { Margin = new Thickness(0, 6, 0, 0) };

    public StatTile()
    {
        Padding = new Thickness(18, 16, 18, 18);
        MinWidth = 160;
        _label.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(Tokens.TextSecondary));
        Child = new StackPanel { Spacing = 4, Children = { _value, _label, _caption, _bar } };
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
        _value.Classes.Set("number", !Updating);
        _value.Classes.Set("num", Updating);
        _value.Classes.Set("strong", Updating);
        _value.FontSize = 28;
        _label.Text = Label;
        _caption.Text = Caption;
        _caption.IsVisible = !string.IsNullOrEmpty(Caption);
        _bar.IsVisible = Bar is not null;
        _bar.Value = Bar ?? 0;
        AutomationProperties.SetName(this, $"{Label}: {Value}");
    }
}

/// <summary>A row of <see cref="StatTile"/>s with 1-DIP Line dividers inside one rounded border (site <c>.tiles</c>);
/// wraps to more rows when narrow.</summary>
public sealed class StatTiles : Border
{
    private readonly WrapPanel _panel = new() { Orientation = Orientation.Horizontal };

    public StatTiles()
    {
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(10);
        ClipToBounds = true;
        Child = _panel;
        Tiles.CollectionChanged += (_, _) => Rebuild();
        this.Bind(BorderBrushProperty, this.GetResourceObservable(Tokens.Line));
        this.Bind(BackgroundProperty, this.GetResourceObservable(Tokens.Card));
    }

    /// <summary>The tiles, left to right.</summary>
    [Content]
    public AvaloniaList<StatTile> Tiles { get; } = [];

    private void Rebuild()
    {
        _panel.Children.Clear();
        for (int i = 0; i < Tiles.Count; i++)
        {
            var tile = Tiles[i];
            tile.BorderThickness = new Thickness(0, 0, i < Tiles.Count - 1 ? 1 : 0, 0);
            tile.Bind(BorderBrushProperty, this.GetResourceObservable(Tokens.Line));
            _panel.Children.Add(tile);
        }
    }
}
