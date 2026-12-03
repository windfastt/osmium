using Osmium.Desktop.Theming;

namespace Osmium.Desktop.Tests.Theming;

public class RailLayoutTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void TheRailIsCompactBelow1000DipsAtEveryScaling(double scaling)
    {
        int at = (int)Math.Round(1000 * scaling);
        Assert.False(RailLayout.IsCompact(at, scaling));
        Assert.True(RailLayout.IsCompact(at - (int)Math.Ceiling(scaling), scaling));
        Assert.False(RailLayout.IsCompact((int)(1040 * scaling), scaling));
        Assert.True(RailLayout.IsCompact((int)(900 * scaling), scaling));
    }

    [Fact]
    public void ThePagesAndShortcutsKeepTodaysOrder()
    {
        Assert.Equal(["Compress", "Jobs", "Archives", "Lab", "Rules", "Cluster", "Settings", "Log"], RailLayout.Pages);
        for (int d = 1; d <= 8; d++) Assert.Equal(RailLayout.Pages[d - 1], RailLayout.PageForShortcut(d));
        Assert.Null(RailLayout.PageForShortcut(0));
        Assert.Null(RailLayout.PageForShortcut(9));
        Assert.Equal(["Settings", "Log"], RailLayout.BottomGroup);
        Assert.Subset(RailLayout.Pages.ToHashSet(), RailLayout.BottomGroup.ToHashSet());
    }

    [Fact]
    public void TheSizesAreTheDesignContracts()
    {
        Assert.Equal(216, RailLayout.Width);
        Assert.Equal(56, RailLayout.CompactWidth);
        Assert.Equal(36, RailLayout.ItemHeight);
        Assert.Equal(4, RailLayout.Inset);
    }
}
