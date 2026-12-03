using System.Text;

namespace Osmium.Desktop.Text;

/// <summary>
/// Plain words for identifiers shown to people: <c>MinimizeToTray</c> reads "Minimize to tray", <c>NextToSource</c>
/// "Next to source". Display only: the raw identifier is what gets saved. Culture-invariant.
/// </summary>
public static class Humanize
{
    /// <summary>Words that keep their own capitals wherever they appear.</summary>
    private static readonly string[] Kept = ["GiB", "MiB", "KiB", "TiB", "PCs", "IDs"];

    /// <summary>
    /// <paramref name="raw"/> as words: a capital starts a new word, which is written in lower case after the first;
    /// runs of capitals stay as they are (AES, CPU, ZIP, URL), digits stay with their word (Lzma2, Win32), and text that
    /// already has spaces, starts in lower case or has no capital inside is returned unchanged.
    /// </summary>
    public static string Words(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Length < 2 || raw.Contains(' ') || !char.IsUpper(raw[0]) || !raw.Skip(1).Any(char.IsUpper)) return raw;
        var words = Split(raw);
        var sb = new StringBuilder(raw.Length + words.Count);
        for (int i = 0; i < words.Count; i++)
        {
            string w = words[i];
            if (i > 0) sb.Append(' ');
            bool keep = i == 0 || IsAcronym(w) || Kept.Contains(w, StringComparer.Ordinal);
            sb.Append(keep ? w : w.ToLowerInvariant());
        }
        return sb.ToString();
    }

    /// <summary>An enum or other identifier choice: the words to show and the raw value to save.</summary>
    public static (string Display, string Value) Choice(string raw) => (Words(raw), raw);

    private static bool IsAcronym(string w)
    {
        int letters = 0;
        foreach (char c in w)
        {
            if (char.IsLower(c)) return false;
            if (char.IsLetter(c)) letters++;
        }
        return letters >= 2;
    }

    private static List<string> Split(string raw)
    {
        var words = new List<string>();
        int start = 0, i = 0;
        while (i < raw.Length)
        {
            if (i > start && KeptAt(raw, i) is { } kept)
            {
                words.Add(raw[start..i]);
                start = i;
            }
            if (i == start && KeptAt(raw, i) is { } k)
            {
                i += k.Length;
                while (i < raw.Length && char.IsDigit(raw[i])) i++;
                words.Add(raw[start..i]);
                start = i;
                continue;
            }
            if (i > start && char.IsUpper(raw[i]))
            {
                bool prevLower = char.IsLower(raw[i - 1]) || char.IsDigit(raw[i - 1]);
                bool acronymEnds = char.IsUpper(raw[i - 1]) && i + 1 < raw.Length && char.IsLower(raw[i + 1]);
                if (prevLower || acronymEnds)
                {
                    words.Add(raw[start..i]);
                    start = i;
                }
            }
            i++;
        }
        if (start < raw.Length) words.Add(raw[start..]);
        return words;
    }

    private static string? KeptAt(string raw, int i)
    {
        foreach (var k in Kept)
            if (string.CompareOrdinal(raw, i, k, 0, k.Length) == 0
                && (i + k.Length == raw.Length || !char.IsLower(raw[i + k.Length])))
                return k;
        return null;
    }
}
