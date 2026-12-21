using System.Globalization;

namespace Osmium.Core.Text;

/// <summary>Dates as listings show them.</summary>
public static class DateText
{
    public const string ListingFormat = "yyyy-MM-dd HH:mm";

    /// <summary>
    /// The local time of <paramref name="utc"/> in the current regional setting, or in the invariant (Gregorian) one
    /// when the date is outside the range of the setting's calendar (the Umm al-Qura calendar covers 1900 to 2077
    /// only); "" for no date.
    /// </summary>
    public static string Local(DateTime? utc, string format = ListingFormat)
    {
        if (utc is not { } u) return "";
        var local = u.ToLocalTime();
        var culture = CultureInfo.CurrentCulture;
        var calendar = culture.DateTimeFormat.Calendar;
        if (local < calendar.MinSupportedDateTime || local > calendar.MaxSupportedDateTime) culture = CultureInfo.InvariantCulture;
        return local.ToString(format, culture);
    }
}
