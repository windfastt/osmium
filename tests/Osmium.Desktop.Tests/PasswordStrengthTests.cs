using Osmium.Desktop.Security;

namespace Osmium.Desktop.Tests;

public class PasswordStrengthTests
{
    [Theory]
    [InlineData("", PasswordLevel.Weak)]
    [InlineData("password", PasswordLevel.Weak)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaa", PasswordLevel.Weak)]       // one character repeated
    [InlineData("abcdefghijklmnopqrstuvwx", PasswordLevel.Weak)]       // one long sequence
    [InlineData("1234567890123", PasswordLevel.Weak)]
    [InlineData("Tr0ub4dor&3", PasswordLevel.Fair)]
    [InlineData("sunsetharbor", PasswordLevel.Fair)]
    [InlineData("correct horse battery staple", PasswordLevel.Strong)]
    [InlineData("granite-otter-velvet-quay", PasswordLevel.Strong)]
    [InlineData("K7#mQ2!vX9@pL4$w", PasswordLevel.Strong)]
    [InlineData("übermäßig-straße-öl", PasswordLevel.Strong)]
    public void Levels(string password, PasswordLevel expected) => Assert.Equal(expected, PasswordStrength.Rate(password).Level);

    [Fact]
    public void EachLevelHasItsWordsAndNoPromise()
    {
        foreach (var p in new[] { "a", "sunsetharbor", "correct horse battery staple" })
        {
            var r = PasswordStrength.Rate(p);
            Assert.StartsWith(r.Level.ToString() + ":", r.Words, StringComparison.Ordinal);
            foreach (var claim in new[] { "unbreakable", "impossible", "years", "centuries", "crack" })
                Assert.DoesNotContain(claim, r.Words, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal("Weak: easy to guess. Use four or more random words.", PasswordStrength.Rate("a").Words);
        Assert.Equal("Fair: longer is safer. Add another word or two.", PasswordStrength.Rate("sunsetharbor").Words);
        Assert.Equal("Strong: long and varied. Keep it unique to this archive.", PasswordStrength.Rate("correct horse battery staple").Words);
        Assert.Equal("Password strength: fair", PasswordStrength.Rate("sunsetharbor").Spoken);
        Assert.Equal(2, PasswordStrength.Rate("sunsetharbor").Segments);
    }
}
