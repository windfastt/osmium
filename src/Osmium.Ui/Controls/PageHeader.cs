using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Osmium.Ui.Controls;

/// <summary>
/// A page's header, as the product page's sections open: a mono uppercase spec line of facts (hidden when empty), the
/// title in Title and a lede in Lede (TextSecondary, wraps at 640 DIPs). Its automation name is the title and its help
/// text the lede.
/// </summary>
public sealed class PageHeader : UserControl
{
    public static readonly StyledProperty<string?> SpecProperty = AvaloniaProperty.Register<PageHeader, string?>(nameof(Spec));
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<PageHeader, string?>(nameof(Title));
    public static readonly StyledProperty<string?> LedeProperty = AvaloniaProperty.Register<PageHeader, string?>(nameof(Lede));

    private readonly TextBlock _spec = new() { Classes = { "spec" } };
    private readonly TextBlock _title = new() { Classes = { "title" } };
    private readonly TextBlock _lede = new() { Classes = { "lede" } };

    public PageHeader()
    {
        _title.Margin = new Thickness(0, 4, 0, 6);
        Content = new StackPanel { Orientation = Orientation.Vertical, Children = { _spec, _title, _lede } };
        Update();
    }

    /// <summary>The spec line ("12 FILES · 3.4 GB"), shown in capitals; hidden when empty.</summary>
    public string? Spec { get => GetValue(SpecProperty); set => SetValue(SpecProperty, value); }
    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Lede { get => GetValue(LedeProperty); set => SetValue(LedeProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SpecProperty || change.Property == TitleProperty || change.Property == LedeProperty) Update();
    }

    private void Update()
    {
        _spec.Text = Spec?.ToUpperInvariant();
        _spec.IsVisible = !string.IsNullOrEmpty(Spec);
        _title.Text = Title;
        _lede.Text = Lede;
        _lede.IsVisible = !string.IsNullOrEmpty(Lede);
        AutomationProperties.SetName(this, Title ?? "");
        AutomationProperties.SetHelpText(this, Lede ?? "");
    }
}
