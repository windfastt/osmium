namespace Osmium.Desktop.Theming;

/// <summary>What a piece of text is, which sets its typeface, size and colour.</summary>
public enum TypeRole
{
    /// <summary>A page's title (site <c>h2</c>).</summary>
    Title,
    /// <summary>Card and dialog headings (site <c>h3</c>).</summary>
    CardHeading,
    /// <summary>The "Osmium" wordmark (site <c>.brand</c>).</summary>
    Brand,
    /// <summary>The line of facts above a title (site <c>.spec</c>).</summary>
    Spec,
    /// <summary>State labels: EXPERIMENTAL, CAUTION, ENCRYPTED (site <c>.tag</c>).</summary>
    Tag,
    /// <summary>Big values that do not change while shown (site <c>.st .v</c>).</summary>
    Number,
    /// <summary>Big values that change while shown: digits of equal width.</summary>
    NumberLive,
    /// <summary>The sentence below a title (site <c>.lede</c>).</summary>
    Lede,
    Body,
    BodyStrong,
    /// <summary>The status line, hints, small notes.</summary>
    Caption,
    /// <summary>File names, paths, archive comments, job and worker names, log messages: text that is not Osmium's own
    /// and may be in any script.</summary>
    UserText,
    /// <summary>Pipelines, logs, JSON.</summary>
    Mono,
    /// <summary>Icons of the navigation rail.</summary>
    Glyph,
    /// <summary>Icons of empty states.</summary>
    GlyphLarge,
}

/// <summary>Which of the colour tokens a role's text uses by default.</summary>
public enum TypeColor { Text, TextSecondary, Muted }

/// <summary>
/// A role's typeface and size. <paramref name="Face"/> is the family name: a bundled font (<paramref name="Bundled"/>,
/// built by tools/fonts from the product page's typefaces at <paramref name="Weight"/> and <paramref name="Width"/>) or
/// a system font. When it is missing, <paramref name="Fallbacks"/> are tried in order. <paramref name="Size"/> and
/// <paramref name="LineHeight"/> are in device-independent pixels (1/96 inch; 0 = the face's own line height).
/// <paramref name="Site"/> is the product page's setting it follows.
/// </summary>
public sealed record TypeSpec(TypeRole Role, string Face, float Size, int Weight, float Width, bool Bundled, bool Uppercase,
    TypeColor Color, IReadOnlyList<string> Fallbacks, string Site, float LineHeight = 0);

/// <summary>The app's type scale: one place for every role's typeface, size and casing.</summary>
public static class TypeScale
{
    /// <summary>System faces. Segoe UI is the static family: Segoe UI Variable renders at wrong weights, so no role uses it.</summary>
    public const string Segoe = "Segoe UI", SegoeSemibold = "Segoe UI Semibold", Cascadia = "Cascadia Mono", Consolas = "Consolas",
        FluentIcons = "Segoe Fluent Icons", Mdl2 = "Segoe MDL2 Assets";

    /// <summary>The bundled faces (tools/fonts/fonts.json), by family name.</summary>
    public const string AnybodyTitle = "Anybody Title", AnybodyHeading = "Anybody Heading", MartianMonoSpec = "Martian Mono Spec",
        InstrumentSansNumber = "Instrument Sans Number", InstrumentSansBody = "Instrument Sans Body";

    /// <summary>The bundled font files (in src/Osmium.Ui/Assets/Fonts), the family each holds and its weight.</summary>
    public static IReadOnlyList<(string File, string Family, int Weight)> BundledFiles { get; } =
    [
        ("AnybodyTitle.ttf", AnybodyTitle, 740), ("AnybodyHeading.ttf", AnybodyHeading, 680),
        ("MartianMonoSpec.ttf", MartianMonoSpec, 500), ("InstrumentSansNumber.ttf", InstrumentSansNumber, 650),
        ("InstrumentSansBody-Regular.ttf", InstrumentSansBody, 400), ("InstrumentSansBody-SemiBold.ttf", InstrumentSansBody, 600),
    ];

    private static readonly string[] DisplayFallbacks = [SegoeSemibold, Segoe];
    private static readonly string[] TextFallbacks = [Segoe];
    private static readonly string[] MonoFallbacks = [Cascadia, Consolas];

    public static IReadOnlyList<TypeSpec> All { get; } =
    [
        // Site h2: Anybody 760, width 70 %, 40 px with line-height 1. Slightly wider and lighter reads better at this size.
        new(TypeRole.Title, AnybodyTitle, 40f, 740, 75f, true, false, TypeColor.Text, DisplayFallbacks, "h2: Anybody 760, 70 %, 40 px", 40f),
        new(TypeRole.CardHeading, AnybodyHeading, 19f, 680, 86f, true, false, TypeColor.Text, DisplayFallbacks, "h3: Anybody 680, 86 %, 19 px"),
        // Site .brand: Anybody 720, 80 %; the title's instance (740, 75 %) is the nearest of the bundled files.
        new(TypeRole.Brand, AnybodyTitle, 19f, 740, 75f, true, false, TypeColor.Text, DisplayFallbacks, ".brand: Anybody 720, 80 %, 19 px"),
        // Site .spec: Martian Mono 500, 87.5 %, 11.5 px, caps, letter-spacing .04em.
        new(TypeRole.Spec, MartianMonoSpec, 11.5f, 500, 87.5f, true, true, TypeColor.Muted, MonoFallbacks, ".spec: Martian Mono 500, 87.5 %, 11.5 px, caps"),
        new(TypeRole.Tag, MartianMonoSpec, 11.5f, 500, 87.5f, true, true, TypeColor.TextSecondary, MonoFallbacks, ".tag: Martian Mono 500, 87.5 %, caps"),
        new(TypeRole.Number, InstrumentSansNumber, 28f, 650, 100f, true, false, TypeColor.Text, DisplayFallbacks, ".st .v: Instrument Sans 650, 28 px"),
        new(TypeRole.NumberLive, Segoe, 28f, 600, 100f, false, false, TypeColor.Text, [SegoeSemibold], ".st .v, tabular digits"),
        new(TypeRole.Lede, InstrumentSansBody, 16f, 400, 100f, true, false, TypeColor.TextSecondary, TextFallbacks, ".lede: 16 px, line 1.6, --ink-2", 25.6f),
        new(TypeRole.Body, InstrumentSansBody, 14f, 400, 100f, true, false, TypeColor.Text, TextFallbacks, "body: Instrument Sans 400, 14 px"),
        new(TypeRole.BodyStrong, InstrumentSansBody, 14f, 600, 100f, true, false, TypeColor.Text, [SegoeSemibold, Segoe], "body, 600"),
        new(TypeRole.Caption, InstrumentSansBody, 13f, 400, 100f, true, false, TypeColor.Muted, TextFallbacks, ".muted: 13 px"),
        new(TypeRole.UserText, Segoe, 14f, 400, 100f, false, false, TypeColor.Text, ["Yu Gothic UI", "Microsoft YaHei UI"], "names and paths in any script"),
        new(TypeRole.Mono, Cascadia, 13f, 400, 100f, false, false, TypeColor.Text, [Consolas], "code: --font-mono on Windows, 13 px"),
        new(TypeRole.Glyph, FluentIcons, 16f, 400, 100f, false, false, TypeColor.Text, [Mdl2], "system icons"),
        new(TypeRole.GlyphLarge, FluentIcons, 32f, 400, 100f, false, false, TypeColor.Muted, [Mdl2], "system icons"),
    ];

    private static readonly Dictionary<TypeRole, TypeSpec> ByRole = All.ToDictionary(s => s.Role);

    public static TypeSpec Get(TypeRole role) => ByRole[role];

    /// <summary>The text a role shows for <paramref name="text"/> (spec lines and tags in capitals).</summary>
    public static string Cased(TypeRole role, string text) =>
        Get(role).Uppercase ? text.ToUpperInvariant() : text;

    /// <summary>
    /// The roles for Osmium's own words (titles, headings, spec lines, tags, values, body text, labels and button words):
    /// only these may use a bundled face, which covers Latin only. Text that is not Osmium's own (file names, paths,
    /// messages) uses <see cref="TypeRole.UserText"/> or <see cref="TypeRole.Mono"/>, which are system faces.
    /// </summary>
    public static IReadOnlySet<TypeRole> OwnWordsRoles { get; } = new HashSet<TypeRole>
    {
        TypeRole.Title, TypeRole.CardHeading, TypeRole.Brand, TypeRole.Spec, TypeRole.Tag, TypeRole.Number,
        TypeRole.Lede, TypeRole.Body, TypeRole.BodyStrong, TypeRole.Caption,
    };

    /// <summary>Roles that show user data: always a system face that covers every script.</summary>
    public static IReadOnlySet<TypeRole> UserDataRoles { get; } = new HashSet<TypeRole> { TypeRole.UserText, TypeRole.Mono };
}
