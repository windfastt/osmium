namespace Osmium.Desktop.Security;

/// <summary>How hard a new password is to guess, in three levels.</summary>
public enum PasswordLevel { Weak, Fair, Strong }

/// <summary>A level and the words that say it (the level is always stated in words, never by colour alone).</summary>
public sealed record PasswordRating(PasswordLevel Level, string Words)
{
    /// <summary>How many of the three segments of the strength bar are filled.</summary>
    public int Segments => (int)Level + 1;

    /// <summary>The level as a screen reader names the bar: "Password strength: fair".</summary>
    public string Spoken => "Password strength: " + Level.ToString().ToLowerInvariant();
}

/// <summary>
/// A local strength hint for new passwords: length, kinds of characters, repeated characters and simple sequences
/// only. It is computed on this PC, with no lists and no network. It is a hint, never a promise: no level says a
/// password cannot be guessed.
/// </summary>
public static class PasswordStrength
{
    public const string WeakWords = "Weak: easy to guess. Use four or more random words.";
    public const string FairWords = "Fair: longer is safer. Add another word or two.";
    public const string StrongWords = "Strong: long and varied. Keep it unique to this archive.";

    public static PasswordRating Rate(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        double effective = EffectiveLength(password);
        int classes = Classes(password);
        int words = password.Split([' ', '-', '_', '.', ','], StringSplitOptions.RemoveEmptyEntries).Count(w => w.Length >= 3);

        var level = effective >= 20 || (effective >= 16 && classes >= 3) || (words >= 4 && effective >= 16) ? PasswordLevel.Strong
            : effective >= 12 || (effective >= 10 && classes >= 3) ? PasswordLevel.Fair
            : PasswordLevel.Weak;
        return new PasswordRating(level, level switch
        {
            PasswordLevel.Strong => StrongWords,
            PasswordLevel.Fair => FairWords,
            _ => WeakWords,
        });
    }

    /// <summary>The length, with a character repeated right after itself and each step of a run like "abcd" or "4321"
    /// counted as a quarter.</summary>
    internal static double EffectiveLength(string s)
    {
        var runes = s.EnumerateRunes().Select(r => r.Value).ToArray();
        double length = 0;
        for (int i = 0; i < runes.Length; i++)
        {
            bool repeat = i > 0 && runes[i] == runes[i - 1];
            bool sequence = i > 1 && Math.Abs(runes[i] - runes[i - 1]) == 1 && runes[i] - runes[i - 1] == runes[i - 1] - runes[i - 2];
            length += repeat || sequence ? 0.25 : 1;
        }
        return length;
    }

    /// <summary>How many kinds of characters: lower-case, upper-case, digits, spaces and symbols, other scripts.</summary>
    internal static int Classes(string s)
    {
        bool lower = false, upper = false, digit = false, symbol = false, other = false;
        foreach (char c in s)
        {
            if (c is >= 'a' and <= 'z') lower = true;
            else if (c is >= 'A' and <= 'Z') upper = true;
            else if (c is >= '0' and <= '9') digit = true;
            else if (c < 128) symbol = true;
            else other = true;
        }
        return (lower ? 1 : 0) + (upper ? 1 : 0) + (digit ? 1 : 0) + (symbol ? 1 : 0) + (other ? 1 : 0);
    }
}
