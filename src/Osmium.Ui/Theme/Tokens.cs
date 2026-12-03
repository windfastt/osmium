using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Osmium.Desktop.Theming;

namespace Osmium.Ui.Theming;

/// <summary>
/// The colour tokens (<see cref="ColorTokens"/>) as theme resources: one brush per token under the token's name
/// ("Card", "Text"; a <c>Color</c> under the name plus "Color"), in a light, a dark and a high-contrast dictionary
/// switched by the theme variant. Pages and controls refer to them with <c>{DynamicResource Card}</c>, never with
/// literal colours, so a theme or contrast change reaches every element at once. The same tokens set Fluent's palette,
/// so the stock controls' templates (text boxes, lists, menus, scroll bars) draw in them too. High contrast takes the
/// system colours.
/// </summary>
public static partial class Tokens
{
    /// <summary>Every token name, in <see cref="ColorToken"/>'s order.</summary>
    public static IReadOnlyList<string> Names { get; } = Enum.GetNames<ColorToken>();

    public const string Page = "Page", Card = "Card", Sunk = "Sunk", Code = "Code", Text = "Text", TextSecondary = "TextSecondary",
        Muted = "Muted", Line = "Line", LineSoft = "LineSoft", LineStrong = "LineStrong", Accent = "Accent", AccentText = "AccentText",
        AccentHover = "AccentHover", AccentPressed = "AccentPressed", AccentInk = "AccentInk", Focus = "Focus", Mark = "Mark",
        MarkRest = "MarkRest", Live = "Live", Warning = "Warning", WarningText = "WarningText", Success = "Success",
        SuccessText = "SuccessText", Danger = "Danger", Subtle = "Subtle";

    /// <summary>The high-contrast theme variant (system colours), based on Dark for Fluent's own fallbacks.</summary>
    public static ThemeVariant HighContrast { get; } = new("HighContrast", ThemeVariant.Dark);

    /// <summary>A token's colour in light or dark.</summary>
    public static Color ColorOf(string token, bool dark) => ColorOf(Enum.Parse<ColorToken>(token), dark);

    public static Color ColorOf(ColorToken token, bool dark) => Color.FromUInt32(0xFF000000u | (uint)ColorTokens.Get(token, dark));

    private static uint Sys(int index, uint fallback) => OperatingSystem.IsWindows() ? FromColorRef(GetSysColor(index)) : fallback;

    /// <summary>
    /// The token colours in high contrast: the system colours on Windows, a black-and-white set elsewhere. Secondary and
    /// muted text is WindowText like all enabled text: in high contrast GrayText means disabled, so only
    /// <see cref="HighContrastDisabledText"/> uses it.
    /// </summary>
    public static Color HighContrastColorOf(ColorToken token)
    {
        uint window = Sys(5, 0x000000), text = Sys(8, 0xFFFFFF), highlight = Sys(13, 0x1AEBFF), highlightText = Sys(14, 0x000000),
            hot = Sys(26, 0x75E9FC);
        uint value = token switch
        {
            ColorToken.Page or ColorToken.Card or ColorToken.Sunk or ColorToken.Code or ColorToken.Subtle => window,
            ColorToken.Accent or ColorToken.AccentHover or ColorToken.AccentPressed or ColorToken.Focus or ColorToken.Mark => highlight,
            ColorToken.AccentText => highlightText,
            ColorToken.AccentInk => hot,
            _ => text,
        };
        return Color.FromUInt32(0xFF000000u | value);
    }

    /// <summary>The text of disabled controls in high contrast: the system's GrayText.</summary>
    public static Color HighContrastDisabledText() => Color.FromUInt32(0xFF000000u | Sys(17, 0x3FF23F));

    /// <summary>The resource disabled controls draw their text in: Muted in light and dark, GrayText in high contrast.</summary>
    public const string DisabledText = "DisabledText";

    private static uint FromColorRef(uint bgr) => ((bgr & 0xFF) << 16) | (bgr & 0xFF00) | ((bgr >> 16) & 0xFF);

    [LibraryImport("user32.dll")]
    private static partial uint GetSysColor(int index);

    /// <summary>Puts the light, dark and high-contrast dictionaries into <paramref name="resources"/>.</summary>
    public static void Install(IResourceDictionary resources)
    {
        resources.ThemeDictionaries[ThemeVariant.Light] = Build(t => ColorOf(t, dark: false), ColorOf(ColorToken.Muted, dark: false));
        resources.ThemeDictionaries[ThemeVariant.Dark] = Build(t => ColorOf(t, dark: true), ColorOf(ColorToken.Muted, dark: true));
        resources.ThemeDictionaries[HighContrast] = Build(HighContrastColorOf, HighContrastDisabledText());
    }

    /// <summary>Rebuilds the high-contrast dictionary from the current system colours (they change with the theme).</summary>
    public static void RefreshHighContrast(IResourceDictionary resources) =>
        resources.ThemeDictionaries[HighContrast] = Build(HighContrastColorOf, HighContrastDisabledText());

    private static ResourceDictionary Build(Func<ColorToken, Color> color, Color disabled)
    {
        var d = new ResourceDictionary();
        foreach (var token in Enum.GetValues<ColorToken>())
        {
            var c = color(token);
            d[token.ToString()] = new SolidColorBrush(c);
            d[token + "Color"] = c;
        }
        // A selected row: Accent at about an eighth over Card, so the row's text keeps its colour and contrast.
        d[DisabledText] = new SolidColorBrush(disabled);
        d["SelectionFill"] = new SolidColorBrush(color(ColorToken.Accent), 0.14);
        return d;
    }

    /// <summary>Fluent's palette for one variant, from the tokens, so its control templates draw in them.</summary>
    public static ColorPaletteResources Palette(Func<ColorToken, Color> c) => new()
    {
        Accent = c(ColorToken.Accent),
        RegionColor = c(ColorToken.Page),
        AltHigh = c(ColorToken.Card), AltMediumHigh = c(ColorToken.Card), AltMedium = c(ColorToken.Card),
        AltMediumLow = c(ColorToken.Card), AltLow = c(ColorToken.Card),
        BaseHigh = c(ColorToken.Text), BaseMediumHigh = c(ColorToken.TextSecondary), BaseMedium = c(ColorToken.Muted),
        BaseMediumLow = c(ColorToken.LineStrong), BaseLow = c(ColorToken.Line),
        ChromeLow = c(ColorToken.Sunk), ChromeMediumLow = c(ColorToken.Card), ChromeMedium = c(ColorToken.Subtle),
        ChromeHigh = c(ColorToken.LineStrong), ChromeAltLow = c(ColorToken.TextSecondary), ChromeGray = c(ColorToken.Muted),
        ChromeDisabledLow = c(ColorToken.Muted), ChromeDisabledHigh = c(ColorToken.Line), ChromeWhite = c(ColorToken.Card),
        ChromeBlackHigh = c(ColorToken.Text), ChromeBlackMedium = c(ColorToken.TextSecondary), ChromeBlackMediumLow = c(ColorToken.Muted),
        ChromeBlackLow = c(ColorToken.Line),
        ListLow = c(ColorToken.Subtle), ListMedium = c(ColorToken.Sunk),
        ErrorText = c(ColorToken.Danger),
    };

    /// <summary>Sets <paramref name="fluent"/>'s light and dark palettes from the tokens.</summary>
    public static void Apply(FluentTheme fluent)
    {
        fluent.Palettes[ThemeVariant.Light] = Palette(t => ColorOf(t, dark: false));
        fluent.Palettes[ThemeVariant.Dark] = Palette(t => ColorOf(t, dark: true));
    }
}
