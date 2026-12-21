using System.Globalization;
using System.Text;

namespace Osmium.Core.Text;

/// <summary>Text from an archive (names, comments, messages) made safe to show in a terminal, a list or a dialog.</summary>
public static class DisplayText
{
    /// <summary>How many characters of an archive's stored properties (comment, creator, profile) are shown.</summary>
    public const int MetadataMax = 500;

    /// <summary>
    /// Makes the characters that change how text looks or where it goes visible, so that two different names never
    /// look the same:
    /// <list type="bullet">
    /// <item>C0 and C1 control characters (including ESC and DEL) become <c>\u001b</c>-style escapes;</item>
    /// <item>format characters (bidirectional controls, zero-width characters, tag characters and the like, read whole
    /// when outside the BMP), line and paragraph separators, default-ignorable code points (assigned or not) and lone
    /// surrogates become <c>&lt;U+202E&gt;</c>-style markers;</item>
    /// <item>a variation selector becomes a marker unless it is the first one after a symbol or emoji (or makes a
    /// keycap); a zero-width joiner is kept only between two emoji or two letters of a script that joins (Arabic, Indic
    /// and the like), and a zero-width non-joiner only between two such letters;</item>
    /// <item>a combining mark becomes a marker when no visible character comes before it (at the start, after a space
    /// or after something escaped);</item>
    /// <item>a backslash before 'u' becomes <c>\</c> and a '&lt;' before "U+" becomes <c>&lt;U+003C&gt;</c>, so
    /// a name that spells an escape never looks like one.</item>
    /// </list>
    /// Everything else, including letters of every script, accents on letters and emoji, is unchanged. Use it once, on
    /// text as the archive or the file system has it; text that may already hold escaped parts goes through
    /// <see cref="Message"/>.
    /// </summary>
    public static string Escape(string s) => Escape(s, int.MaxValue, spelled: true);

    /// <summary>
    /// A message that may already hold escaped names (an error, a warning, a log line), made safe to show: the same
    /// characters as in <see cref="Escape(string)"/> are made visible, but a backslash or a '&lt;' is left as it is, so
    /// an escaped name in it stays as it was. Applying it again changes nothing.
    /// </summary>
    public static string Message(string s) => Escape(s, int.MaxValue, spelled: false);

    /// <summary>
    /// <see cref="Escape(string)"/> shown in at most <paramref name="max"/> characters: longer text ends in "…" and is
    /// cut between characters, escapes and markers, never inside one. Only as much of <paramref name="s"/> is read as
    /// is shown, so a huge string costs no more than a short one.
    /// </summary>
    public static string Escape(string s, int max) => Escape(s, max, spelled: true);

    /// <param name="spelled">Whether a backslash or '&lt;' that spells an escape or a marker is escaped too.</param>
    private static string Escape(string s, int max, bool spelled)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        StringBuilder? sb = null;
        int written = 0, cutWritten = 0, cutRead = 0;
        var last = Base.None; // the last visible character a mark or a variation selector can sit on
        int i = 0;
        while (i < s.Length)
        {
            int cp, n;
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                cp = char.ConvertToUtf32(s[i], s[i + 1]);
                n = 2;
            }
            else
            {
                cp = s[i];
                n = 1;
            }
            string? replacement = Replacement(s, i + n, cp, spelled, ref last);
            if (replacement is null) sb?.Append(s, i, n);
            else (sb ??= new StringBuilder(Math.Min(s.Length, max) + 16).Append(s, 0, i)).Append(replacement);
            written += replacement?.Length ?? n;
            i += n;
            if (written > max) break;
            if (written < max)
            {
                cutWritten = written;
                cutRead = i;
            }
        }
        if (written <= max) return sb?.ToString() ?? s;
        return (sb is null ? s[..cutRead] : sb.ToString(0, cutWritten)) + "…";
    }

    /// <summary>What <paramref name="cp"/> is shown as, or null to show it as it is.</summary>
    /// <param name="next">Where the text after <paramref name="cp"/> starts in <paramref name="s"/>.</param>
    private static string? Replacement(string s, int next, int cp, bool spelled, ref Base last)
    {
        int lastBase = last.Cp;
        if (cp < 0x20 || cp is >= 0x7F and <= 0x9F)
        {
            last = Base.None;
            return "\\u" + cp.ToString("x4", CultureInfo.InvariantCulture);
        }
        if (spelled && cp == '\\' && next < s.Length && s[next] == 'u')
        {
            last = new Base(cp);
            return "\\u005c";
        }
        if (spelled && cp == '<' && s.AsSpan(next).StartsWith("U+", StringComparison.Ordinal))
        {
            last = new Base(cp);
            return "<U+003C>";
        }
        if (cp is >= 0xD800 and <= 0xDFFF) return Marker(cp, ref last);
        if (IsVariationSelector(cp))
        {
            bool keycap = lastBase is >= '0' and <= '9' or '#' or '*' && RuneAt(s, next) == 0x20E3;
            // Only one selector per symbol is kept, the first: a kept one leaves the base as it is (a joiner or a
            // keycap mark may follow) and marks it as taken, so every later one is shown, with or without marks
            // between them.
            if (last.SelectorKept || !(IsSymbol(lastBase) || keycap)) return Marker(cp, ref last);
            last = last with { SelectorKept = true };
            return null;
        }
        if (cp is 0x200C or 0x200D)
        {
            int after = RuneAt(s, next);
            bool kept = (IsJoining(lastBase) && IsJoining(after)) || (cp == 0x200D && IsEmoji(lastBase) && IsEmoji(after));
            if (!kept) return Marker(cp, ref last);
            last = Base.None;
            return null;
        }
        var category = CharUnicodeInfo.GetUnicodeCategory(cp);
        if (category is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            || IsDefaultIgnorable(cp))
            return Marker(cp, ref last);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            return lastBase < 0 ? Marker(cp, ref last) : null;
        last = category is UnicodeCategory.SpaceSeparator ? Base.None : new Base(cp);
        return null;
    }

    /// <summary>The character marks and a variation selector sit on (<see cref="Cp"/>, -1 for none), and whether a
    /// selector after it was already kept.</summary>
    private readonly record struct Base(int Cp, bool SelectorKept = false)
    {
        public static readonly Base None = new(-1);
    }

    private static string Marker(int cp, ref Base last)
    {
        last = Base.None;
        return "<U+" + cp.ToString("X4", CultureInfo.InvariantCulture) + ">";
    }

    private static int RuneAt(string s, int i) =>
        i >= s.Length ? -1
        : char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? char.ConvertToUtf32(s[i], s[i + 1])
        : s[i];

    private static bool IsVariationSelector(int cp) => cp is (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF);

    /// <summary>An emoji (or an emoji modifier) on either side of a zero-width joiner in an emoji sequence.</summary>
    private static bool IsEmoji(int cp) => cp >= 0 && CharUnicodeInfo.GetUnicodeCategory(cp)
        is UnicodeCategory.OtherSymbol or UnicodeCategory.ModifierSymbol;

    /// <summary>A symbol or emoji that a variation selector may follow.</summary>
    private static bool IsSymbol(int cp) => cp >= 0 && CharUnicodeInfo.GetUnicodeCategory(cp)
        is UnicodeCategory.OtherSymbol or UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol or UnicodeCategory.ModifierSymbol;

    /// <summary>A letter or mark of a script whose letters join or form conjuncts, where ZWJ and ZWNJ change the
    /// spelling: Arabic, Syriac, Thaana, N'Ko, the Indic scripts, Myanmar, Khmer, Mongolian and Arabic presentation forms.</summary>
    private static bool IsJoining(int cp) =>
        cp is (>= 0x0600 and <= 0x07FF) or (>= 0x0860 and <= 0x08FF) or (>= 0x0900 and <= 0x0DFF) or (>= 0x1000 and <= 0x109F)
            or (>= 0x1780 and <= 0x18AF) or (>= 0xA8E0 and <= 0xA8FF) or (>= 0xFB50 and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFE)
        && CharUnicodeInfo.GetUnicodeCategory(cp) <= UnicodeCategory.OtherLetter;

    /// <summary>Default_Ignorable_Code_Point (Unicode's DerivedCoreProperties) outside the format characters, plus the
    /// unassigned code points reserved as default-ignorable.</summary>
    private static bool IsDefaultIgnorable(int cp) =>
        cp is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or (>= 0x2060 and <= 0x206F)
            or 0x3164 or 0xFFA0 or (>= 0xFFF0 and <= 0xFFF8) or (>= 0xE0000 and <= 0xE0FFF);

    /// <summary>
    /// At most <paramref name="max"/> characters, ending in "…" when cut. Never splits a surrogate pair, and never cuts
    /// a marker that <see cref="Escape(string)"/> writes ("\u001b", "&lt;U+202E&gt;", "&lt;U+E0001&gt;"): such a pair or marker is kept whole or
    /// left out.
    /// </summary>
    public static string Truncate(string s, int max)
    {
        if (s.Length <= max) return s;
        if (max <= 0) return "";
        return s[..CutAt(s, max - 1)] + "…";
    }

    /// <summary>
    /// The nearest place at or before <paramref name="i"/> (or after it, with <paramref name="after"/>) where
    /// <paramref name="s"/> may be cut: never between the two halves of a surrogate pair, and never inside a marker
    /// that <see cref="Escape(string)"/> writes. Every shortened display (<see cref="Truncate"/>, an ellipsis in the
    /// middle of a path) cuts only there.
    /// </summary>
    public static int CutAt(string s, int i, bool after = false)
    {
        if (i <= 0) return 0;
        if (i >= s.Length) return s.Length;
        if (char.IsHighSurrogate(s[i - 1])) return after ? i + 1 : i - 1;
        for (int start = Math.Max(0, i - 9); start < i; start++)
            if (MarkerEnd(s, start) is var end && end > i) return after ? end : start;
        return i;
    }

    /// <summary>Where the marker starting at <paramref name="i"/> ends, or -1 when none starts there.</summary>
    private static int MarkerEnd(string s, int i)
    {
        if (s[i] == '\\' && i + 6 <= s.Length && s[i + 1] == 'u' && IsHex(s.AsSpan(i + 2, 4))) return i + 6;
        if (s[i] == '<' && s.AsSpan(i).StartsWith("<U+", StringComparison.Ordinal))
            for (int digits = 4; digits <= 6 && i + 4 + digits <= s.Length; digits++)
                if (s[i + 3 + digits] == '>' && IsHex(s.AsSpan(i + 3, digits))) return i + 4 + digits;
        return -1;

        static bool IsHex(ReadOnlySpan<char> span) => !span.ContainsAnyExcept("0123456789abcdefABCDEF");
    }
}
