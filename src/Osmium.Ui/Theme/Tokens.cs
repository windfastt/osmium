using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Osmium.Ui.Theming;

/// <summary>
/// The colour tokens as theme resources: one brush per token under the token's name ("Card", "Text"; a
/// <c>Color</c> under the name plus "Color"), in a light, a dark and a high-contrast dictionary switched by the theme
/// variant. Pages and controls refer to them with <c>{DynamicResource Card}</c>, never with literal colours, so a theme
/// or contrast change reaches every element at once. The values are the product page's (the light and dark tables of
/// the design contract); high contrast takes the system colours.
/// </summary>
public static class Tokens
{
    /// <summary>Every token name, in the contract's order.</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        Page, Card, Sunk, Code, Text, TextSecondary, Muted, Line, LineSoft, LineStrong, Accent, AccentText, AccentHover,
        AccentPressed, AccentInk, Focus, Mark, MarkRest, Live, Warning, WarningText, Success, SuccessText, Danger, Subtle,
    ];

    public const string Page = "Page", Card = "Card", Sunk = "Sunk", Code = "Code", Text = "Text", TextSecondary = "TextSecondary",
        Muted = "Muted", Line = "Line", LineSoft = "LineSoft", LineStrong = "LineStrong", Accent = "Accent", AccentText = "AccentText",
        AccentHover = "AccentHover", AccentPressed = "AccentPressed", AccentInk = "AccentInk", Focus = "Focus", Mark = "Mark",
        MarkRest = "MarkRest", Live = "Live", Warning = "Warning", WarningText = "WarningText", Success = "Success",
        SuccessText = "SuccessText", Danger = "Danger", Subtle = "Subtle";

    /// <summary>The high-contrast theme variant (system colours).</summary>
    public static ThemeVariant HighContrast { get; } = new("HighContrast", ThemeVariant.Dark);

    private static readonly Dictionary<string, (uint Light, uint Dark)> Values = new()
    {
        [Page] = (0xEEF0F4, 0x0E0F13), [Card] = (0xFFFFFF, 0x17181E), [Sunk] = (0xE4E7ED, 0x121318), [Code] = (0xF6F7F9, 0x121318),
        [Text] = (0x14151B, 0xECEEF4), [TextSecondary] = (0x3D404D, 0xC3C6D1), [Muted] = (0x5F6372, 0x9296A4),
        [Line] = (0xD5D9E2, 0x2A2C35), [LineSoft] = (0xE2E5EB, 0x202229), [LineStrong] = (0xB9BFCB, 0x3D404B),
        [Accent] = (0x3A2A96, 0xB3A9FF), [AccentText] = (0xFFFFFF, 0x121218), [AccentHover] = (0x2C1F7A, 0xCBC4FF),
        [AccentPressed] = (0x221766, 0xDAD5FF), [AccentInk] = (0x3A2A96, 0xB3A9FF), [Focus] = (0x3A2A96, 0xB3A9FF),
        [Mark] = (0x5B4BD5, 0x9085E9), [MarkRest] = (0x8E93A3, 0x666B7A), [Live] = (0x1592C8, 0x3BB8EE),
        [Warning] = (0xC2410C, 0xF0702A), [WarningText] = (0xB43C00, 0xF0702A), [Success] = (0x0F7A3D, 0x3CCF7A),
        [SuccessText] = (0x0D6E37, 0x3CCF7A), [Danger] = (0xC42B1C, 0xFF6363), [Subtle] = (0xE4E7ED, 0x1C1D24),
    };

    /// <summary>A token's colour in light or dark.</summary>
    public static Color ColorOf(string token, bool dark) => Color.FromUInt32(0xFF000000u | (dark ? Values[token].Dark : Values[token].Light));

    /// <summary>Puts the light, dark and high-contrast dictionaries into <paramref name="resources"/>.</summary>
    public static void Install(IResourceDictionary resources)
    {
        resources.ThemeDictionaries[ThemeVariant.Light] = Build(dark: false);
        resources.ThemeDictionaries[ThemeVariant.Dark] = Build(dark: true);
        resources.ThemeDictionaries[HighContrast] = Build(dark: true);
    }

    private static ResourceDictionary Build(bool dark)
    {
        var d = new ResourceDictionary();
        foreach (var name in Names)
        {
            var c = ColorOf(name, dark);
            d[name] = new SolidColorBrush(c);
            d[name + "Color"] = c;
        }
        return d;
    }
}
