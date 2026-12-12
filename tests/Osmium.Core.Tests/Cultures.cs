using System.Globalization;

namespace Osmium.Core.Tests;

/// <summary>Runs code under a regional setting: Arabic (Umm al-Qura calendar), Swedish (minus sign U+2212, comma
/// decimals) and Turkish (dotted and dotless i) are the ones that break culture-sensitive code.</summary>
internal static class Cultures
{
    public static readonly string[] Hard = ["ar-SA", "sv-SE", "tr-TR"];

    public static void Under(string name, Action action)
    {
        var (culture, ui) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
            action();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, ui);
        }
    }
}
