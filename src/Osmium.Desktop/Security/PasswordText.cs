using System.Globalization;

namespace Osmium.Desktop.Security;

/// <summary>Checks a new password's text before an archive is made with it.</summary>
public static class PasswordText
{
    /// <summary>The longest password the dialog takes (1 MiB of text).</summary>
    public const int MaxLength = 1 << 20;

    public const string Empty = "The password cannot be empty.";
    public const string Mismatch = "The passwords do not match.";
    public const string Invisible = "The password holds invisible characters (often from pasting). Type it again, without them.";
    public const string TooLong = "The password is longer than 1 MiB of text.";

    /// <summary>
    /// Why a NEW password cannot be used, or null. Invisible characters (control characters, C1 controls and format
    /// characters such as zero-width spaces and direction marks) are refused rather than removed: removing them would
    /// set a password other than the one shown, and one typed into a masked box could never be typed again.
    /// </summary>
    public static string? ProblemOfNew(string password, string? confirm)
    {
        if (password.Length == 0) return Empty;
        if (password.Length > MaxLength) return TooLong;
        if (HasInvisible(password)) return Invisible;
        if (confirm is not null && !string.Equals(password, confirm, StringComparison.Ordinal)) return Mismatch;
        return null;
    }

    /// <summary>Control characters (C0, DEL, C1) and format characters (Unicode category Cf) other than the joiners
    /// that some scripts need inside words (ZWJ, ZWNJ).</summary>
    public static bool HasInvisible(string s)
    {
        foreach (char c in s)
        {
            if (c < 0x20 || c is >= '\u007F' and <= '\u009F') return true;
            if (c is '‌' or '‍') continue;
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format) return true;
        }
        return false;
    }
}
