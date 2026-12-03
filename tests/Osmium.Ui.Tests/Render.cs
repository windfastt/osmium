using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Osmium.Ui.Tests;

/// <summary>
/// Renders a view headless at a size and theme and saves the frame as <c>&lt;id&gt;-&lt;light|dark|hc&gt;.png</c> under
/// the folder <c>OSMIUM_UI_SHOTS</c> names (nothing is saved when it is not set). Renders are compared only within one
/// run, never with committed images.
/// </summary>
public static class Render
{
    public static string? ShotsFolder => Environment.GetEnvironmentVariable("OSMIUM_UI_SHOTS") is { Length: > 0 } d ? d : null;

    /// <summary>Hosts <paramref name="content"/> in a window of the given size and theme, lays it out and renders it.</summary>
    public static Window Host(Control content, double width, double height, ThemeVariant? theme = null)
    {
        var w = new Window { Width = width, Height = height, Content = content, RequestedThemeVariant = theme ?? ThemeVariant.Light };
        w.Show();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        return w;
    }

    /// <summary>Saves the window's current frame as <paramref name="id"/> with the theme's suffix; returns the path or null.</summary>
    public static string? Shoot(Window w, string id)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = w.CaptureRenderedFrame();
        if (ShotsFolder is not { } dir || frame is null) return null;
        Directory.CreateDirectory(dir);
        string suffix = w.ActualThemeVariant == ThemeVariant.Dark ? "dark" : w.ActualThemeVariant == ThemeVariant.Light ? "light" : "hc";
        string path = Path.Combine(dir, $"{id}-{suffix}.png");
        frame.Save(path, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        return path;
    }
}
