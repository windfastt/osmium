using Avalonia.Styling;
using Osmium.Ui.Controls;
using Osmium.Ui.Kit;

namespace Osmium.Ui.Tests.Kit;

/// <summary>The kit specimen renders in every theme and passes the layout audit.</summary>
public class SpecimenTests
{
    public static TheoryData<string> Themes => new() { "light", "dark" };

    private static ThemeVariant Variant(string theme) => theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;

    [Theory]
    [MemberData(nameof(Themes))]
    public Task TheSpecimenRendersAndIsClean(string theme) => Headless.Run(() =>
    {
        foreach (var part in new[] { 1, 2 })
        {
            var w = Render.Host(new Specimen(part), 1040, 1600, Variant(theme));
            Render.Shoot(w, $"kit-specimen-{(part == 1 ? "a" : "b")}");
            var findings = LayoutAudit.Run(w);
            Assert.True(findings.Count == 0, string.Join("\n", findings));
            w.Close();
        }
    });
}
