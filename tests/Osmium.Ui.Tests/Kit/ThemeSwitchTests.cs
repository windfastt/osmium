using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Theming;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Tests.Kit;

/// <summary>Light, dark and high contrast switch at runtime and reach every token; motion follows Windows' setting.</summary>
[Collection(nameof(ThemeSwitchTests))]
[CollectionDefinition(nameof(ThemeSwitchTests), DisableParallelization = true)]
public class ThemeSwitchTests
{
    private static Color Brush(Control c, string token)
    {
        Assert.True(c.TryFindResource(token, c.ActualThemeVariant, out var v), token);
        return Assert.IsType<SolidColorBrush>(v).Color;
    }

    [Fact]
    public Task EveryTokenFollowsTheVariant() => Headless.Run(() =>
    {
        var app = Application.Current!;
        var probe = new Border();
        var w = new Window { Content = probe };
        w.Show();
        try
        {
            foreach (var (choice, dark) in new[] { (ThemeMode.Light, false), (ThemeMode.Dark, true) })
            {
                ThemeFollower.Choice = choice;
                ThemeFollower.Apply(app);
                Dispatcher.UIThread.RunJobs();
                foreach (var token in Enum.GetValues<ColorToken>())
                    Assert.Equal(Tokens.ColorOf(token, dark), Brush(probe, token.ToString()));
            }
            ThemeFollower.HighContrastOverride = true;
            ThemeFollower.Apply(app);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Tokens.HighContrast, app.ActualThemeVariant);
            foreach (var token in Enum.GetValues<ColorToken>())
                Assert.Equal(Tokens.HighContrastColorOf(token), Brush(probe, token.ToString()));
        }
        finally
        {
            ThemeFollower.HighContrastOverride = null;
            ThemeFollower.Choice = ThemeMode.Light;
            ThemeFollower.Apply(app);
            w.Close();
        }
    });

    [Fact]
    public Task TransitionsFollowWindowsAnimationSetting() => Headless.Run(() =>
    {
        var app = Application.Current!;
        try
        {
            ThemeFollower.MotionOverride = false;
            ThemeFollower.Apply(app);
            Assert.False(ThemeFollower.TransitionsOn);
            ThemeFollower.MotionOverride = true;
            ThemeFollower.Apply(app);
            Assert.True(ThemeFollower.TransitionsOn);
        }
        finally { ThemeFollower.MotionOverride = null; ThemeFollower.Apply(app); }
    });

    [Fact]
    public Task FluentControlsDrawInTheTokens() => Headless.Run(() =>
    {
        var app = Application.Current!;
        ThemeFollower.Choice = ThemeMode.Dark;
        ThemeFollower.Apply(app);
        try
        {
            var box = new TextBox();
            var w = new Window { Content = box, Width = 300, Height = 100 };
            w.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Tokens.ColorOf(ColorToken.Card, dark: true), ((ISolidColorBrush)box.Background!).Color);
            Assert.Equal(ThemeVariant.Dark, w.ActualThemeVariant);
            w.Close();
        }
        finally { ThemeFollower.Choice = ThemeMode.Light; ThemeFollower.Apply(app); }
    });
}
