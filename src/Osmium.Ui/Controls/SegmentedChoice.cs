using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Controls;

/// <summary>
/// A segmented choice (site <c>.seg</c>): one 1-DIP Line border, radius 8, segments separated by LineSoft, the
/// selected one on Sunk in BodyStrong. Radio semantics: each segment is a radio button for screen readers, the arrow
/// keys move between segments, Space selects, Tab enters and leaves the group. <see cref="SelectedIndex"/> is -1 when
/// nothing is selected.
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
        Child = _panel;
        this.Bind(BorderBrushProperty, this.GetResourceObservable(Tokens.Line));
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
                var r = new RadioButton { Content = value[i], GroupName = _group, IsChecked = i == SelectedIndex, MinHeight = 32 };
                AutomationProperties.SetName(r, value[i]);
                r.IsCheckedChanged += (_, _) => { if (r.IsChecked == true) SelectedIndex = index; };
                _panel.Children.Add(r);
            }
        }
    }

    public int SelectedIndex { get => GetValue(SelectedIndexProperty); set => SetValue(SelectedIndexProperty, value); }

    /// <summary>The selected segment's word, or null.</summary>
    public string? SelectedItem => SelectedIndex >= 0 && SelectedIndex < _items.Count ? _items[SelectedIndex] : null;

    /// <summary>Raised when <see cref="SelectedIndex"/> changes.</summary>
    public event EventHandler? SelectionChanged;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SelectedIndexProperty) return;
        for (int i = 0; i < _panel.Children.Count; i++)
            if (_panel.Children[i] is RadioButton r) r.IsChecked = i == SelectedIndex;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }
}
