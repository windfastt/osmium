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

    /// <summary>Fluent's resources for the text of disabled stock controls.</summary>
    internal static IReadOnlyList<string> DisabledKeys { get; } =
    [
        "ComboBoxForegroundDisabled", "ComboBoxDropDownGlyphForegroundDisabled", "ComboBoxPlaceHolderForegroundDisabled",
        "CheckBoxForegroundUncheckedDisabled", "CheckBoxForegroundCheckedDisabled", "CheckBoxForegroundIndeterminateDisabled",
        "RadioButtonForegroundDisabled", "TextControlForegroundDisabled", "TextControlPlaceholderForegroundDisabled",
        "ToggleSwitchContentForegroundDisabled", "ButtonForegroundDisabled", "NumericUpDownForegroundDisabled",
    ];

    /// <summary>Fluent's resources for placeholder text.</summary>
    internal static IReadOnlyList<string> PlaceholderKeys { get; } =
        ["TextControlPlaceholderForeground", "TextControlPlaceholderForegroundPointerOver", "TextControlPlaceholderForegroundFocused",
         "ComboBoxPlaceHolderForeground"];

    /// <summary>The thickness of card and box borders: 1 DIP, 2 in high contrast.</summary>
    public const string BorderWidth = "BorderWidth";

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
        resources.ThemeDictionaries[HighContrast] = HighContrastDictionary();
    }

    /// <summary>The high-contrast dictionary: the tokens from the system colours, and Fluent's own colours and the brushes
    /// of its stock parts (check marks, combo arrows, placeholders) from them too. Fluent's palettes take only light and
    /// dark, so these keys are set here, where they are found first.</summary>
    private static ResourceDictionary HighContrastDictionary()
    {
        var d = Build(HighContrastColorOf, HighContrastDisabledText());
        // Solid 2-px borders in high contrast: cards and boxes stay visible as outlines in the window-text colour.
        d[BorderWidth] = new Avalonia.Thickness(2);
        var palette = Palette(HighContrastColorOf);
        Color window = HighContrastColorOf(ColorToken.Page), text = HighContrastColorOf(ColorToken.Text),
            highlight = HighContrastColorOf(ColorToken.Accent), highlightText = HighContrastColorOf(ColorToken.AccentText);
        foreach (var (key, value) in new (string, Color)[]
        {
            ("SystemAccentColor", highlight), ("SystemAccentColorDark1", highlight), ("SystemAccentColorDark2", highlight),
            ("SystemAccentColorDark3", highlight), ("SystemAccentColorLight1", highlight), ("SystemAccentColorLight2", highlight),
            ("SystemAccentColorLight3", highlight), ("SystemRegionColor", palette.RegionColor),
            ("SystemAltHighColor", window), ("SystemAltMediumHighColor", window), ("SystemAltMediumColor", window),
            ("SystemAltMediumLowColor", window), ("SystemAltLowColor", window),
            ("SystemBaseHighColor", text), ("SystemBaseMediumHighColor", text), ("SystemBaseMediumColor", text),
            ("SystemBaseMediumLowColor", text), ("SystemBaseLowColor", text),
            ("SystemChromeLowColor", window), ("SystemChromeMediumLowColor", window), ("SystemChromeMediumColor", window),
            ("SystemChromeHighColor", text), ("SystemChromeAltLowColor", text), ("SystemChromeGrayColor", text),
            ("SystemChromeWhiteColor", window), ("SystemChromeBlackHighColor", text), ("SystemChromeBlackMediumColor", text),
            ("SystemChromeBlackMediumLowColor", text), ("SystemChromeBlackLowColor", text),
            ("SystemChromeDisabledLowColor", HighContrastDisabledText()), ("SystemChromeDisabledHighColor", HighContrastDisabledText()),
            ("SystemListLowColor", window), ("SystemListMediumColor", window), ("SystemErrorTextColor", text),
        })
            d[key] = value;
        var hl = new SolidColorBrush(highlight);
        foreach (var key in new[]
        {
            "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundFillCheckedPointerOver", "CheckBoxCheckBackgroundFillCheckedPressed",
            "CheckBoxCheckBackgroundStrokeChecked", "CheckBoxCheckBackgroundStrokeCheckedPointerOver", "CheckBoxCheckBackgroundStrokeCheckedPressed",
            "CheckBoxCheckBackgroundFillIndeterminate", "CheckBoxCheckBackgroundStrokeIndeterminate",
            "RadioButtonOuterEllipseCheckedFill", "RadioButtonOuterEllipseCheckedStroke", "ToggleSwitchFillOn", "ToggleSwitchStrokeOn",
        })
            d[key] = hl;
        var hlText = new SolidColorBrush(highlightText);
        foreach (var key in new[] { "CheckBoxCheckGlyphForegroundChecked", "CheckBoxCheckGlyphForegroundCheckedPointerOver",
            "CheckBoxCheckGlyphForegroundCheckedPressed", "CheckBoxCheckGlyphForegroundIndeterminate", "RadioButtonCheckGlyphFill", "ToggleSwitchKnobFillOn" })
            d[key] = hlText;
        var fore = new SolidColorBrush(text);
        foreach (var key in new[] { "ComboBoxDropDownGlyphForeground", "ComboBoxDropDownGlyphForegroundPointerOver",
            "ComboBoxDropDownGlyphForegroundPressed", "CheckBoxCheckBackgroundStrokeUnchecked", "ComboBoxBorderBrush", "TextControlBorderBrush" })
            d[key] = fore;
        var win = new SolidColorBrush(window);
        foreach (var key in new[] { "CheckBoxCheckGlyphForegroundUnchecked", "CheckBoxCheckGlyphForegroundUncheckedPointerOver",
            "CheckBoxCheckGlyphForegroundUncheckedPressed", "CheckBoxCheckBackgroundFillUnchecked", "CheckBoxCheckBackgroundFillUncheckedPointerOver",
            "SystemControlBackgroundAltHighBrush", "SystemControlBackgroundChromeMediumBrush", "SystemControlBackgroundChromeMediumLowBrush",
            "SystemControlBackgroundAltMediumLowBrush", "SystemControlPageBackgroundAltHighBrush" })
            d[key] = win;
        // Fluent's shared brushes, which its templates use directly: text, glyphs and borders in WindowText.
        foreach (var key in new[] { "SystemControlForegroundBaseHighBrush", "SystemControlForegroundBaseMediumHighBrush",
            "SystemControlForegroundBaseMediumBrush", "SystemControlForegroundBaseMediumLowBrush", "SystemControlForegroundBaseLowBrush",
            "SystemControlForegroundChromeHighBrush", "SystemControlForegroundChromeBlackHighBrush", "SystemControlHighlightBaseHighBrush",
            "SystemControlHighlightBaseMediumHighBrush", "SystemControlForegroundAltHighBrush", "ScrollBarButtonArrowForeground",
            "ScrollBarButtonArrowForegroundPointerOver", "ScrollBarButtonArrowForegroundPressed" })
            d[key] = fore;
        foreach (var key in new[] { "SystemControlHighlightAccentBrush", "SystemControlForegroundAccentBrush", "SystemControlHighlightListAccentLowBrush" })
            d[key] = hl;
        // Disabled check boxes and radio buttons: outlines and checked marks in GrayText on the window colour.
        var gray = new SolidColorBrush(HighContrastDisabledText());
        foreach (var key in new[] { "CheckBoxCheckBackgroundStrokeUncheckedDisabled", "CheckBoxCheckBackgroundStrokeCheckedDisabled",
            "CheckBoxCheckBackgroundFillCheckedDisabled", "CheckBoxCheckBackgroundStrokeIndeterminateDisabled", "CheckBoxCheckBackgroundFillIndeterminateDisabled",
            "RadioButtonOuterEllipseStrokeDisabled", "RadioButtonOuterEllipseCheckedStrokeDisabled", "RadioButtonOuterEllipseCheckedFillDisabled",
            "CheckBoxBorderBrushUncheckedDisabled", "CheckBoxBorderBrushCheckedDisabled",
            // Disabled text boxes (the Archives search box before an archive is open): a GrayText outline.
            "TextControlBorderBrushDisabled" })
            d[key] = gray;
        foreach (var key in new[] { "CheckBoxCheckBackgroundFillUncheckedDisabled", "CheckBoxCheckGlyphForegroundUncheckedDisabled",
            "CheckBoxCheckGlyphForegroundCheckedDisabled", "CheckBoxCheckGlyphForegroundIndeterminateDisabled", "RadioButtonOuterEllipseFillDisabled",
            "RadioButtonCheckGlyphFillDisabled", "CheckBoxBackgroundUncheckedDisabled", "CheckBoxBackgroundCheckedDisabled",
            "TextControlBackgroundDisabled" })
            d[key] = win;
        // Placeholders are hints, not disabled text: WindowText like other text in high contrast.
        foreach (var key in PlaceholderKeys) d[key] = fore;
        return d;
    }

    /// <summary>Rebuilds the high-contrast dictionary from the current system colours (they change with the theme).</summary>
    public static void RefreshHighContrast(IResourceDictionary resources) =>
        resources.ThemeDictionaries[HighContrast] = HighContrastDictionary();

    private static ResourceDictionary Build(Func<ColorToken, Color> color, Color disabled)
    {
        var d = new ResourceDictionary
        {
            [BorderWidth] = new Avalonia.Thickness(1),
            // The corner between two scroll bars: no square of Fluent's grey.
            ["ScrollViewerScrollBarsSeparatorBackground"] = Brushes.Transparent,
            ["ScrollBarsSeparatorBackground"] = Brushes.Transparent,
        };
        foreach (var token in Enum.GetValues<ColorToken>())
        {
            var c = color(token);
            d[token.ToString()] = new SolidColorBrush(c);
            d[token + "Color"] = c;
        }
        // A selected row: Accent at about an eighth over Card, so the row's text keeps its colour and contrast.
        var disabledBrush = new SolidColorBrush(disabled);
        d[DisabledText] = disabledBrush;
        // Fluent's stock controls: disabled text and placeholders in the disabled colour (a declared pair on every
        // surface; GrayText in high contrast), never Fluent's own greys.
        foreach (var key in DisabledKeys) d[key] = disabledBrush;
        var placeholder = new SolidColorBrush(color(ColorToken.Muted));
        foreach (var key in PlaceholderKeys) d[key] = placeholder;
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
