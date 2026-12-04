using System.Globalization;

namespace Osmium.Core.Text;

/// <summary>How <see cref="Units.Size"/> writes a size.</summary>
/// <param name="ByteFormat">A composite format for sizes under 1,024 bytes, such as "{0} B" or "{0:N0} bytes"; null
/// when even those are shown in the first unit that has a format.</param>
/// <param name="OneByte">The text for exactly one byte ("1 byte"), or null to use <paramref name="ByteFormat"/>.</param>
/// <param name="Steps">Each larger unit, a factor of 1,024 apart, with the number format it is written in ("KiB", "F1");
/// a unit without a format is never used. The last one takes any larger value.</param>
public sealed record SizeStyle(string? ByteFormat, string? OneByte, IReadOnlyList<(string Unit, string? Format)> Steps)
{
    /// <summary>"512 B", "1.5 KB", "12.4 MB", "3.21 GB" (units of 1,024).</summary>
    public static SizeStyle Short { get; } = new("{0} B", null, [("KB", "F1"), ("MB", "F1"), ("GB", "F2")]);

    /// <summary>"512 B", "1.5 KiB", "12.4 MiB", "3.21 GiB".</summary>
    public static SizeStyle Binary { get; } = new("{0} B", null, [("KiB", "F1"), ("MiB", "F1"), ("GiB", "F2")]);
}

/// <summary>
/// Sizes and durations for people to read, the same under every regional setting. Each value is rounded to what will
/// be shown before its unit is picked, so 1,048,575 bytes is "1.0 MiB", not "1024.0 KiB", and 59.6 seconds is
/// "1m 00s", not "60s". A duration that is not a finite, non-negative number shows as "?".
/// </summary>
public static class Units
{
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public static string Size(long bytes, SizeStyle style)
    {
        if (bytes == 1 && style.OneByte is { } one) return one;
        if (style.ByteFormat is { } byteFormat && (bytes < 1024 || style.Steps.Count == 0)) return string.Format(C, byteFormat, bytes);
        double value = bytes;
        string text = "";
        for (int i = 0; i < style.Steps.Count; i++)
        {
            value /= 1024;
            var (unit, format) = style.Steps[i];
            if (format is null) continue;
            text = value.ToString(format, C) + " " + unit;
            // Rounded up to 1,024 of this unit: it is one of the next.
            if (Math.Abs(double.Parse(value.ToString(format, C), NumberStyles.Number, C)) < 1024) break;
        }
        return text;
    }

    /// <summary>"59s", "1m 05s", "2h 03m".</summary>
    public static string CompactDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "?";
        double s = Math.Round(seconds, MidpointRounding.AwayFromZero);
        if (s < 60) return string.Create(C, $"{s:F0}s");
        if (s < 3600) return string.Create(C, $"{Math.Floor(s / 60):F0}m {s % 60:00}s");
        double m = Math.Round(seconds / 60, MidpointRounding.AwayFromZero);
        return string.Create(C, $"{Math.Floor(m / 60):F0}h {m % 60:00}m");
    }

    /// <summary>"&lt;1 s", "45 s", "3 min", "2.5 h".</summary>
    public static string WordDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "?";
        if (seconds < 1) return "<1 s";
        double s = Math.Round(seconds, MidpointRounding.AwayFromZero);
        if (s < 120) return string.Create(C, $"{s:F0} s");
        double m = Math.Round(seconds / 60, MidpointRounding.AwayFromZero);
        if (m < 120) return string.Create(C, $"{m:F0} min");
        return string.Create(C, $"{seconds / 3600:F1} h");
    }
}
