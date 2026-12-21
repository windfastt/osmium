using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Osmium.Desktop.Theming;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Host;

/// <summary>
/// The title bar and border in the product's colours on Windows 11: dark mode for the caption buttons (attribute 20,
/// or 19 on builds before 20H1), and from build 22000 the caption in Page, its text in Text, the border in Line and
/// round corners for dialogs. In high contrast the system draws them (the colours are reset to its default). Set when
/// each window opens and again when its theme changes. A refused call changes nothing else: its result is kept for
/// the self-test and the window looks as Windows draws it.
/// </summary>
internal static partial class WindowChrome
{
    private const int UseImmersiveDarkMode = 20, UseImmersiveDarkModeOld = 19, CornerPreference = 33, BorderColor = 34,
        CaptionColor = 35, TextColor = 36;
    private const uint ColorDefault = 0xFFFFFFFF;
    private const int CornerRound = 2;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, int> Results = [];

    /// <summary>Each DWM call's HRESULT from the last time a window's chrome was set, by attribute name.</summary>
    public static IReadOnlyDictionary<string, int> LastResults
    {
        get { lock (Gate) return new Dictionary<string, int>(Results); }
    }

    /// <summary>Follows every window of the process: when it opens and when its theme changes.</summary>
    public static void Install()
    {
        if (!OperatingSystem.IsWindows()) return;
        Window.WindowOpenedEvent.AddClassHandler<Window>((w, _) => Apply(w), RoutingStrategies.Direct);
        TopLevel.ActualThemeVariantProperty.Changed.AddClassHandler<Window, ThemeVariant>((w, _) => { if (w.IsVisible) Apply(w); });
    }

    /// <summary>Sets <paramref name="window"/>'s caption and border colours; nothing off Windows or before its handle exists.</summary>
    public static void Apply(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == 0) return;
        var variant = window.ActualThemeVariant;
        bool hc = variant == Tokens.HighContrast, dark = hc || variant == ThemeVariant.Dark;
        var results = new Dictionary<string, int>();
        int on = dark ? 1 : 0;
        int hr = Set(hwnd, UseImmersiveDarkMode, on);
        results["DWMWA_USE_IMMERSIVE_DARK_MODE"] = hr;
        if (hr < 0) results["DWMWA_USE_IMMERSIVE_DARK_MODE (19)"] = Set(hwnd, UseImmersiveDarkModeOld, on);
        if (Environment.OSVersion.Version.Build >= 22000)
        {
            results["DWMWA_CAPTION_COLOR"] = Set(hwnd, CaptionColor, hc ? ColorDefault : ColorRef(ColorToken.Page, dark));
            results["DWMWA_TEXT_COLOR"] = Set(hwnd, TextColor, hc ? ColorDefault : ColorRef(ColorToken.Text, dark));
            results["DWMWA_BORDER_COLOR"] = Set(hwnd, BorderColor, hc ? ColorDefault : ColorRef(ColorToken.Line, dark));
            if (window is ThemedDialog) results["DWMWA_WINDOW_CORNER_PREFERENCE"] = Set(hwnd, CornerPreference, CornerRound);
        }
        lock (Gate)
        {
            Results.Clear();
            foreach (var (k, v) in results) Results[k] = v;
        }
        foreach (var (k, v) in results)
            if (v < 0) Desktop.Link.AppLog.Info($"Window chrome: {k} was refused (0x{v:X8}); Windows' own colours stay.");
    }

    /// <summary>A token as a COLORREF (0x00BBGGRR).</summary>
    internal static uint ColorRef(ColorToken token, bool dark)
    {
        var c = Tokens.ColorOf(token, dark);
        return (uint)(c.R | (c.G << 8) | (c.B << 16));
    }

    private static int Set(nint hwnd, int attribute, int value)
    {
        try { return DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return e.HResult; }
    }

    private static int Set(nint hwnd, int attribute, uint value) => Set(hwnd, attribute, unchecked((int)value));

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
