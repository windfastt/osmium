using Osmium.Core.Text;

namespace Osmium.Core.Tests;

/// <summary>Sizes and durations are rounded first and then given their unit, so a value never shows as "1024.0 KiB"
/// or "60s".</summary>
public class UnitsTests
{
    private static readonly SizeStyle Binary = new("{0} B", null, [("KiB", "F1"), ("MiB", "F1"), ("GiB", "F2")]);
    private static readonly SizeStyle Words = new("{0:N0} bytes", "1 byte", [("KB", "0.#"), ("MB", "0.#"), ("GB", "0.##"), ("TB", "#,0.##")]);

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.0 KiB")]
    [InlineData(1536, "1.5 KiB")]
    [InlineData(1048575, "1.0 MiB")] // 1023.999 KiB rounds to 1024.0, which is 1.0 MiB
    [InlineData(1048524, "1023.9 KiB")]
    [InlineData(1073741823, "1.00 GiB")]
    [InlineData(5L << 40, "5120.00 GiB")] // the last unit takes whatever is left
    public void BinarySizes(long bytes, string expected) => Assert.Equal(expected, Units.Size(bytes, Binary));

    [Theory]
    [InlineData(1, "1 byte")]
    [InlineData(1000, "1,000 bytes")]
    [InlineData(1048575, "1 MB")]
    [InlineData(1099511627775, "1 TB")]
    public void WordSizes(long bytes, string expected) => Assert.Equal(expected, Units.Size(bytes, Words));

    [Theory]
    [InlineData(512L << 10, "0.5 MiB")]
    [InlineData((1L << 30) - 1, "1 GiB")]
    [InlineData(1932735283, "1.8 GiB")]
    public void SizesFromAGivenUnit(long bytes, string expected) =>
        Assert.Equal(expected, Units.Size(bytes, new SizeStyle(null, null, [("KiB", null), ("MiB", "#,0.#"), ("GiB", "#,0.#")])));

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(59.4, "59s")]
    [InlineData(59.6, "1m 00s")]
    [InlineData(3599.6, "1h 00m")]
    [InlineData(3629.9, "1h 00m")]
    [InlineData(3630, "1h 01m")]
    [InlineData(double.NaN, "?")]
    [InlineData(double.PositiveInfinity, "?")]
    [InlineData(-1, "?")]
    public void CompactDurations(double seconds, string expected) => Assert.Equal(expected, Units.CompactDuration(seconds));

    [Theory]
    [InlineData(0.4, "<1 s")]
    [InlineData(119.4, "119 s")]
    [InlineData(119.6, "2 min")]
    [InlineData(7199, "2.0 h")]
    [InlineData(double.NaN, "?")]
    public void WordDurations(double seconds, string expected) => Assert.Equal(expected, Units.WordDuration(seconds));

    [Fact]
    public void TheSameUnderEveryCulture()
    {
        foreach (var name in new[] { "ar-SA", "sv-SE", "tr-TR", "de-DE" })
            Cultures.Under(name, () =>
            {
                Assert.Equal("1.5 KiB", Units.Size(1536, Binary));
                Assert.Equal("1,000 bytes", Units.Size(1000, Words));
                Assert.Equal("2.0 h", Units.WordDuration(7199));
            });
    }
}
