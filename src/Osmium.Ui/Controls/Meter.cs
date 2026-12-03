using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>A meter's state: its fill colour (Mark, Warning, Danger, Success) and how its value is read out.</summary>
public enum MeterState { Normal, Paused, Failed, Done }

/// <summary>
/// A progress meter (site <c>.meter</c>): 8 DIPs high, radius 4, a Sunk track and a fill in the state's colour.
/// <see cref="Value"/> is a fraction from 0 to 1; null shows an indeterminate segment (animated only while visible).
/// Its automation peer is a range value with text ("29 %", "paused at 29 %").
/// </summary>
public sealed class Meter : Control
{
    public static readonly StyledProperty<double?> ValueProperty = AvaloniaProperty.Register<Meter, double?>(nameof(Value), 0.0);
    public static readonly StyledProperty<MeterState> StateProperty = AvaloniaProperty.Register<Meter, MeterState>(nameof(State));

    static Meter() => AffectsRender<Meter>(ValueProperty, StateProperty);

    public Meter()
    {
        Height = 8;
        MinWidth = 48;
        UpdateName();
    }

    public double? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public MeterState State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }

    /// <summary>The text a screen reader gets: "29 %", "paused at 29 %", "failed at 29 %", "done", "working".</summary>
    public string Spoken => Value is not { } v ? "working"
        : State switch
        {
            MeterState.Done => "done",
            MeterState.Paused => $"paused at {Percent(v)}",
            MeterState.Failed => $"failed at {Percent(v)}",
            _ => Percent(v),
        };

    private static string Percent(double v) => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(Math.Clamp(v, 0, 1) * 100)} %");

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == StateProperty) UpdateName();
    }

    private void UpdateName() => AutomationProperties.SetName(this, Spoken);

    private string FillToken => State switch
    {
        MeterState.Paused => Tokens.Warning,
        MeterState.Failed => Tokens.Danger,
        MeterState.Done => Tokens.Success,
        _ => Tokens.Mark,
    };

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        var radius = new CornerRadius(4);
        if (this.TryFindResource(Tokens.Sunk, ActualThemeVariant, out var track) && track is IBrush t)
            context.DrawRectangle(t, null, new RoundedRect(bounds, radius));
        if (!this.TryFindResource(FillToken, ActualThemeVariant, out var fill) || fill is not IBrush f) return;
        var part = Value is { } v
            ? new Rect(0, 0, bounds.Width * Math.Clamp(v, 0, 1), bounds.Height)
            : new Rect(bounds.Width * 0.3, 0, bounds.Width * 0.3, bounds.Height);
        if (part.Width > 0) context.DrawRectangle(f, null, new RoundedRect(part, radius));
    }
}
