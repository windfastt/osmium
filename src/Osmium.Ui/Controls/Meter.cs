using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>A meter's state: its fill colour (Mark, Warning, Danger, Success) and how its value is read out.</summary>
public enum MeterState { Normal, Paused, Failed, Done }

/// <summary>
/// A progress meter (site <c>.meter</c>): 8 DIPs high, radius 4, a Sunk track and a fill in the state's colour.
/// <see cref="Value"/> is a fraction from 0 to 1; null shows an indeterminate segment that moves only while the meter
/// is visible and Windows' animation effects are on. Its automation peer is a read-only range value (0–100) whose name
/// says it in words ("29 %", "paused at 29 %").
/// </summary>
public sealed class Meter : Control
{
    public static readonly StyledProperty<double?> ValueProperty = AvaloniaProperty.Register<Meter, double?>(nameof(Value), 0.0);
    public static readonly StyledProperty<MeterState> StateProperty = AvaloniaProperty.Register<Meter, MeterState>(nameof(State));

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private double _phase;

    static Meter() => AffectsRender<Meter>(ValueProperty, StateProperty);

    public Meter()
    {
        Height = 8;
        MinWidth = 48;
        _timer.Tick += (_, _) =>
        {
            if (!IsEffectivelyVisible) { _timer.Stop(); return; }
            _phase = (_phase + 0.012) % 1.3;
            InvalidateVisual();
        };
        UpdateName();
    }

    public double? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public MeterState State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }

    /// <summary>The indeterminate segment is moving (attached, visible, no value, motion on).</summary>
    public bool Animating => _timer.IsEnabled;

    /// <summary>The text a screen reader gets: "29 %", "paused at 29 %", "failed at 29 %", "done", "working".</summary>
    public string Spoken => Value is not { } v ? (State == MeterState.Done ? "done" : "working")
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
        if (change.Property == ValueProperty || change.Property == IsVisibleProperty) UpdateTimer();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void UpdateTimer()
    {
        bool run = Value is null && IsEffectivelyVisible && VisualRoot is not null && ThemeFollower.MotionOn();
        if (run && !_timer.IsEnabled) _timer.Start();
        else if (!run && _timer.IsEnabled) _timer.Stop();
    }

    private void UpdateName() => AutomationProperties.SetName(this, Spoken);

    /// <summary>The token the fill is drawn in.</summary>
    public string FillToken => State switch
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
        Rect part;
        if (Value is { } v) part = new Rect(0, 0, bounds.Width * Math.Clamp(v, 0, 1), bounds.Height);
        else
        {
            double width = bounds.Width * 0.3, x = bounds.Width * (_phase - 0.3);
            part = new Rect(Math.Max(0, x), 0, Math.Max(0, Math.Min(bounds.Width, x + width) - Math.Max(0, x)), bounds.Height);
        }
        if (part.Width > 0)
            using (context.PushClip(new RoundedRect(bounds, radius)))
                context.DrawRectangle(f, null, new RoundedRect(part, radius));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new MeterPeer(this);

    /// <summary>A read-only progress bar for UI Automation: the value in percent, the state in its name.</summary>
    internal sealed class MeterPeer(Meter owner) : ControlAutomationPeer(owner), IRangeValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;
        protected override string GetNameCore() => owner.Spoken;
        public bool IsReadOnly => true;
        public double Minimum => 0;
        public double Maximum => 100;
        public double Value => Math.Round(Math.Clamp(owner.Value ?? 0, 0, 1) * 100);
        public double LargeChange => 10;
        public double SmallChange => 1;
        public void SetValue(double value) => throw new InvalidOperationException("A meter is read-only.");
    }
}
