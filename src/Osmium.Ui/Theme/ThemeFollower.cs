using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Platform;
using Avalonia.Styling;

namespace Osmium.Ui.Theming;

/// <summary>
/// Follows Windows' app theme (light or dark) and its high-contrast setting, at start and while the window process runs,
/// and adds the 0.12 s colour transitions only while Windows' animation effects are on. UI thread only.
/// </summary>
public static partial class ThemeFollower
{
    private static readonly Uri MotionStyles = new("avares://Osmium.Window/Theme/Motion.axaml");
    private static StyleInclude? _motion;

    /// <summary>Tests: forces the contrast and motion settings instead of asking the platform (null: ask it).</summary>
    internal static bool? HighContrastOverride { get; set; }
    internal static bool? MotionOverride { get; set; }

    /// <summary>The Theme setting (System follows Windows). High contrast wins over it.</summary>
    public static Osmium.Desktop.Settings.ThemeMode Choice { get; set; } = Osmium.Desktop.Settings.ThemeMode.System;

    /// <summary>Applies the current settings to <paramref name="app"/> and follows their changes.</summary>
    public static void Start(Application app)
    {
        Apply(app);
        if (app.PlatformSettings is { } settings)
            settings.ColorValuesChanged += (_, _) => Apply(app);
    }

    /// <summary>Whether Windows asks for high contrast now.</summary>
    public static bool HighContrastOn(Application app) =>
        HighContrastOverride ?? app.PlatformSettings?.GetColorValues().ContrastPreference == ColorContrastPreference.High;

    /// <summary>Whether Windows' animation effects are on (<c>SPI_GETCLIENTAREAANIMATION</c>; on where it cannot be asked).</summary>
    public static bool MotionOn()
    {
        if (MotionOverride is { } forced) return forced;
        if (!OperatingSystem.IsWindows()) return true;
        int on = 1;
        return !SystemParametersInfo(0x1042, 0, ref on, 0) || on != 0;
    }

    /// <summary>Applies the theme variant, the high-contrast colours and the motion setting.</summary>
    public static void Apply(Application app)
    {
        if (HighContrastOn(app))
        {
            Tokens.RefreshHighContrast(app.Resources);
            app.RequestedThemeVariant = Tokens.HighContrast;
        }
        else
        {
            app.RequestedThemeVariant = Choice switch
            {
                Osmium.Desktop.Settings.ThemeMode.Light => ThemeVariant.Light,
                Osmium.Desktop.Settings.ThemeMode.Dark => ThemeVariant.Dark,
                _ => ThemeVariant.Default,
            };
        }
        bool motion = MotionOn();
        if (motion && _motion is null)
        {
            _motion = new StyleInclude(MotionStyles) { Source = MotionStyles };
            app.Styles.Add(_motion);
        }
        else if (!motion && _motion is not null)
        {
            app.Styles.Remove(_motion);
            _motion = null;
        }
    }

    /// <summary>Whether the colour transitions are in effect now.</summary>
    public static bool TransitionsOn => _motion is not null;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, ref int value, uint winIni);
}
