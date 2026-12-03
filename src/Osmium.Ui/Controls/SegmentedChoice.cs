using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>
/// A segmented choice (site <c>.seg</c>): one 1-DIP Line border, radius 8, segments separated by LineSoft, the selected
/// one on Sunk in SemiBold. Radio semantics: each segment is a radio button for screen readers; Tab enters the group at
/// the selected segment and leaves it; the arrow keys move and select; Space selects. <see cref="SelectedIndex"/> is -1
/// when nothing is selected.
/// </summary>
public sealed class SegmentedChoice : Border
{
    public static readonly StyledProperty<int> SelectedIndexProperty = AvaloniaProperty.Register<SegmentedChoice, int>(nameof(SelectedIndex), -1);

    private readonly StackPanel _panel = new() { Orientation = Orientation.Horizontal };
    private readonly string _group = "seg-" + Guid.NewGuid().ToString("N");
    private IReadOnlyList<string> _items = [];

    public SegmentedChoice()
    {
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        HorizontalAlignment = HorizontalAlignment.Left;
        ClipToBounds = true;
        Child = _panel;
        KeyboardNavigation.SetTabNavigation(_panel, KeyboardNavigationMode.Once);
        this.Bind(BorderBrushProperty, this.GetResourceObservable(Tokens.Line));
        this.Bind(BackgroundProperty, this.GetResourceObservable(Tokens.Card));
        AddHandler(KeyDownEvent, OnArrow, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>The segments' words, left to right.</summary>
    public IReadOnlyList<string> Items
    {
        get => _items;
        set
        {
            _items = value;
            _panel.Children.Clear();
            for (int i = 0; i < value.Count; i++)
            {
                int index = i;
                var r = new RadioButton { Content = value[i], GroupName = _group, IsChecked = i == SelectedIndex, Classes = { "segment" } };
                if (i > 0) r.Classes.Add("divided");
                AutomationProperties.SetName(r, value[i]);
                r.IsCheckedChanged += (_, _) => { if (r.IsChecked == true) SelectedIndex = index; };
                _panel.Children.Add(r);
            }
            UpdateTabStop();
        }
    }

    public int SelectedIndex { get => GetValue(SelectedIndexProperty); set => SetValue(SelectedIndexProperty, value); }

    /// <summary>The selected segment's word, or null.</summary>
    public string? SelectedItem => SelectedIndex >= 0 && SelectedIndex < _items.Count ? _items[SelectedIndex] : null;

    /// <summary>The segments (radio buttons), left to right.</summary>
    public IReadOnlyList<RadioButton> Segments => _panel.Children.OfType<RadioButton>().ToList();

    /// <summary>Raised when <see cref="SelectedIndex"/> changes.</summary>
    public event EventHandler? SelectionChanged;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SelectedIndexProperty) return;
        for (int i = 0; i < _panel.Children.Count; i++)
            if (_panel.Children[i] is RadioButton r) r.IsChecked = i == SelectedIndex;
        UpdateTabStop();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateTabStop()
    {
        var segments = Segments;
        int stop = SelectedIndex >= 0 && SelectedIndex < segments.Count ? SelectedIndex : 0;
        for (int i = 0; i < segments.Count; i++) KeyboardNavigation.SetIsTabStop(segments[i], i == stop);
    }

    /// <summary>Moves the selection by <paramref name="step"/> (wrapping) and focuses the new segment.</summary>
    public void Move(int step)
    {
        if (_items.Count == 0) return;
        int next = ((SelectedIndex < 0 ? 0 : SelectedIndex) + step + _items.Count) % _items.Count;
        SelectedIndex = next;
        Segments[next].Focus(NavigationMethod.Directional);
    }

    private void OnArrow(object? sender, KeyEventArgs e)
    {
        int step = e.Key switch { Key.Left or Key.Up => -1, Key.Right or Key.Down => 1, _ => 0 };
        if (step == 0) return;
        Move(step);
        e.Handled = true;
    }
}
