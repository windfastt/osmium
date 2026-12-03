using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Desktop.Theming;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Tests;

/// <summary>
/// Renders a view or window headless at a size, theme (light, dark or high contrast) and render scaling, and saves the
/// frame as <c>&lt;id&gt;-&lt;light|dark|hc&gt;[@&lt;scale&gt;].png</c> under the folder <c>OSMIUM_UI_SHOTS</c> names,
/// with the boxes of its named and classed elements in a <c>.boxes.json</c> beside it (nothing is saved when it is not
/// set). Tests assert instead of comparing with golden images: sampled colours equal their tokens within ±2 per channel,
/// boxes keep the spacing rules, the layout audit is clean and the automation tree has the expected names and roles.
/// Renders are compared only within one run, never across machines.
/// </summary>
public static class Render
{
    /// <summary>The scalings a round looks at.</summary>
    public static IReadOnlyList<double> Scalings { get; } = [1.0, 1.25, 1.5, 2.0];

    public static string? ShotsFolder => Environment.GetEnvironmentVariable("OSMIUM_UI_SHOTS") is { Length: > 0 } d ? d : null;

    /// <summary>The theme variant for "light", "dark" or "hc".</summary>
    public static ThemeVariant Variant(string theme) => theme switch
    {
        "dark" => ThemeVariant.Dark,
        "hc" => Tokens.HighContrast,
        _ => ThemeVariant.Light,
    };

    /// <summary>Hosts <paramref name="content"/> in a window of the given size, theme and scaling, lays it out and renders it.</summary>
    public static Window Host(Control content, double width, double height, ThemeVariant? theme = null, double scale = 1.0) =>
        Show(new Window { Width = width, Height = height, Content = content, RequestedThemeVariant = theme ?? ThemeVariant.Light }, scale);

    /// <summary>Shows a window (a dialog, the main window) at a scaling and renders it.</summary>
    public static T Show<T>(T window, double scale = 1.0) where T : Window
    {
        window.Show();
        if (scale != 1.0) window.SetRenderScaling(scale);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        return window;
    }

    /// <summary>The theme's short name in file names.</summary>
    public static string Suffix(Window w) =>
        w.ActualThemeVariant == Tokens.HighContrast ? "hc" : w.ActualThemeVariant == ThemeVariant.Dark ? "dark" : "light";

    /// <summary>The window's current frame (physical pixels).</summary>
    public static WriteableBitmap Frame(Window w)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var frame = w.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame was rendered.");
        using (frame)
        {
            using var ms = new MemoryStream();
            frame.Save(ms, new PngBitmapEncoderOptions());
            ms.Position = 0;
            return WriteableBitmap.Decode(ms);
        }
    }

    /// <summary>Saves the window's current frame as <paramref name="id"/> with the theme's and scaling's suffix, and its
    /// boxes beside it; returns the PNG's path or null.</summary>
    public static string? Shoot(Window w, string id)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = w.CaptureRenderedFrame();
        if (ShotsFolder is not { } dir || frame is null) return null;
        Directory.CreateDirectory(dir);
        double scale = w.RenderScaling;
        string name = $"{id}-{Suffix(w)}" + (scale == 1.0 ? "" : "@" + scale.ToString("0.##", CultureInfo.InvariantCulture));
        string path = Path.Combine(dir, name + ".png");
        frame.Save(path, new PngBitmapEncoderOptions());
        File.WriteAllText(Path.Combine(dir, name + ".boxes.json"), BoxesJson(w));
        return path;
    }

    /// <summary>One element's box in DIPs, relative to the window.</summary>
    public sealed record Box(string Type, string? Name, string[] Classes, double X, double Y, double Width, double Height);

    /// <summary>The boxes of the visible elements that have a name or a class, in tree order.</summary>
    public static IReadOnlyList<Box> Boxes(Window w)
    {
        var boxes = new List<Box>();
        foreach (var v in w.GetVisualDescendants().OfType<Control>())
        {
            if (!v.IsEffectivelyVisible || (v.Name is null && v.Classes.Count == 0)) continue;
            if (v.TranslatePoint(new Point(0, 0), w) is not { } at) continue;
            boxes.Add(new Box(v.GetType().Name, v.Name, v.Classes.Where(c => !c.StartsWith(':')).ToArray(),
                Math.Round(at.X, 2), Math.Round(at.Y, 2), Math.Round(v.Bounds.Width, 2), Math.Round(v.Bounds.Height, 2)));
        }
        return boxes;
    }

    private static string BoxesJson(Window w)
    {
        using var ms = new MemoryStream();
        using (var j = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            j.WriteStartArray();
            foreach (var b in Boxes(w))
            {
                j.WriteStartObject();
                j.WriteString("type", b.Type);
                if (b.Name is not null) j.WriteString("name", b.Name);
                j.WriteStartArray("classes");
                foreach (var c in b.Classes) j.WriteStringValue(c);
                j.WriteEndArray();
                j.WriteNumber("x", b.X);
                j.WriteNumber("y", b.Y);
                j.WriteNumber("width", b.Width);
                j.WriteNumber("height", b.Height);
                j.WriteEndObject();
            }
            j.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>The colour of the frame at a point in DIPs (the window's scaling applied).</summary>
    public static Color Sample(WriteableBitmap frame, Window w, Point dip)
    {
        int x = (int)(dip.X * w.RenderScaling), y = (int)(dip.Y * w.RenderScaling);
        using var fb = frame.Lock();
        if (x < 0 || y < 0 || x >= fb.Size.Width || y >= fb.Size.Height) throw new ArgumentOutOfRangeException(nameof(dip));
        uint p = (uint)System.Runtime.InteropServices.Marshal.ReadInt32(fb.Address, y * fb.RowBytes + x * 4);
        // BGRA or RGBA in memory, little-endian.
        bool rgba = fb.Format == Avalonia.Platform.PixelFormat.Rgba8888;
        byte c0 = (byte)p, c1 = (byte)(p >> 8), c2 = (byte)(p >> 16), a = (byte)(p >> 24);
        return rgba ? Color.FromArgb(a, c0, c1, c2) : Color.FromArgb(a, c2, c1, c0);
    }

    /// <summary>Asserts that the frame at <paramref name="dip"/> is the token's colour in the window's theme, within ±2 per channel.</summary>
    public static void AssertToken(WriteableBitmap frame, Window w, Point dip, ColorToken token, string what)
    {
        var expected = Expected(w, token);
        var actual = Sample(frame, w, dip);
        bool close = Math.Abs(expected.R - actual.R) <= 2 && Math.Abs(expected.G - actual.G) <= 2 && Math.Abs(expected.B - actual.B) <= 2;
        Assert.True(close, $"{what}: expected {token} {expected} at {dip} in {Suffix(w)}, found {actual}");
    }

    /// <summary>A token's colour in the window's theme.</summary>
    public static Color Expected(Window w, ColorToken token) =>
        w.ActualThemeVariant == Tokens.HighContrast ? Tokens.HighContrastColorOf(token) : Tokens.ColorOf(token, w.ActualThemeVariant == ThemeVariant.Dark);

    /// <summary>The automation tree under <paramref name="root"/> as (role, name) pairs, in tree order.</summary>
    public static IReadOnlyList<(AutomationControlType Role, string Name)> Automation(Control root)
    {
        var list = new List<(AutomationControlType, string)>();
        void Walk(AutomationPeer peer)
        {
            list.Add((peer.GetAutomationControlType(), peer.GetName()));
            foreach (var child in peer.GetChildren()) Walk(child);
        }
        Walk(ControlAutomationPeer.CreatePeerForElement(root));
        return list;
    }
}
