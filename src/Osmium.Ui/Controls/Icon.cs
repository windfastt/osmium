using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Osmium.Ui.Controls;

/// <summary>
/// One of Osmium's icons (<c>Theme/Icons.axaml</c>), stroked in <see cref="Foreground"/> at 1.5 DIPs on a 16-DIP grid
/// and scaled to the control's size (16 by default). <see cref="Kind"/> is the icon's name: Archive, Folder, File,
/// Search, Info, Warning, Error, Check, ChevronRight, ChevronDown, Up, Back, Forward, Copy, Open, Pause, Play, Stop,
/// Menu, Settings, Log, Cluster, Lab, Rules, Jobs, Compress. Decorative: it has no automation peer of its own.
/// </summary>
public sealed class Icon : Control
{
    public static readonly StyledProperty<string?> KindProperty = AvaloniaProperty.Register<Icon, string?>(nameof(Kind));
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextBlock.ForegroundProperty.AddOwner<Icon>();

    /// <summary>Every icon name, in the order above.</summary>
    public static IReadOnlyList<string> Names { get; } =
    [
        "Archive", "Folder", "File", "Search", "Info", "Warning", "Error", "Check", "ChevronRight", "ChevronDown", "Up",
        "Back", "Forward", "Copy", "Open", "Pause", "Play", "Stop", "Menu", "Settings", "Log", "Cluster", "Lab", "Rules",
        "Jobs", "Compress",
    ];

    static Icon() => AffectsRender<Icon>(KindProperty, ForegroundProperty);

    public Icon()
    {
        Width = 16;
        Height = 16;
    }

    public string? Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>The icon's path data on its 16-DIP grid; null for an unknown name.</summary>
    public static Geometry? Geometry(string kind) =>
        Application.Current?.TryGetResource("Icon." + kind, null, out var g) == true ? g as Geometry : null;

    public override void Render(DrawingContext context)
    {
        if (Kind is null || Geometry(Kind) is not { } g || Foreground is null) return;
        double scale = Math.Min(Bounds.Width, Bounds.Height) / 16;
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
            context.DrawGeometry(null, new Pen(Foreground, 1.5 / scale, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), g);
    }
}
