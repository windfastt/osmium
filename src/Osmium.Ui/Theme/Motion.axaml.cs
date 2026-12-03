using Avalonia.Styling;

namespace Osmium.Ui.Theming;

/// <summary>The colour transitions, compiled from <c>Motion.axaml</c> (no loading at run time).</summary>
public partial class MotionStyles : Styles
{
    public MotionStyles() => Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(this);
}
