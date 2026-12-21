using System.Globalization;

namespace Osmium.Core.Crypto;

/// <summary>Sizes in messages about memory, in binary units: "512 bytes", "64 KiB", "1.8 GiB".</summary>
internal static class SizeText
{
    public static string Format(long bytes) => Text.Units.Size(bytes, Style);

    private static readonly Text.SizeStyle Style = new("{0:N0} bytes", null, [("KiB", "0.#"), ("MiB", "0.#"), ("GiB", "#,0.##")]);

    /// <summary>An exact amount of KiB in the largest unit that divides it: "1 GiB", "256 MiB", "4,100 KiB".</summary>
    public static string ExactKiB(long kib) =>
        kib != 0 && kib % (1 << 20) == 0 ? (kib >> 20).ToString("N0", CultureInfo.InvariantCulture) + " GiB"
        : kib != 0 && kib % (1 << 10) == 0 ? (kib >> 10).ToString("N0", CultureInfo.InvariantCulture) + " MiB"
        : kib.ToString("N0", CultureInfo.InvariantCulture) + " KiB";
}
