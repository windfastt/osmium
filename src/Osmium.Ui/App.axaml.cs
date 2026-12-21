using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Osmium.Ui.Host;
using Osmium.Ui.Theming;

namespace Osmium.Ui;

/// <summary>
/// The window process's application: the theme (tokens, metrics, icons and styles) and the host link. Closing the last
/// window never ends the process (<see cref="ShutdownMode.OnExplicitShutdown"/>): it ends by the linger rule or when the
/// tray process tells it to.
/// </summary>
public sealed class App : Application
{
    /// <summary>The link to the tray process; an offline link until <see cref="Program"/> connects one.</summary>
    public HostLink Host
    {
        get => _host;
        internal set
        {
            _host.Settings.Changed -= FollowTheme;
            _host = value;
            _host.Settings.Changed += FollowTheme;
            FollowTheme();
        }
    }

    private HostLink _host = HostLink.Offline();

    /// <summary>The Theme setting applies at once (Light, Dark, or following Windows), with no restart.</summary>
    private void FollowTheme()
    {
        var choice = _host.Settings.Current.General.Theme;
        if (choice == ThemeFollower.Choice && _themeApplied) return;
        _themeApplied = true;
        ThemeFollower.Choice = choice;
        ThemeFollower.Apply(this);
    }

    private bool _themeApplied;

    /// <summary>What the process does once Avalonia has started (set by <see cref="Program"/> before it starts).</summary>
    internal static Action<IClassicDesktopStyleApplicationLifetime>? Startup { get; set; }

    /// <summary>The running application (null before Avalonia has started).</summary>
    public static App? Instance => Current as App;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Tokens.Install(Resources);
        foreach (var fluent in Styles.OfType<Avalonia.Themes.Fluent.FluentTheme>()) Tokens.Apply(fluent);
        ThemeFollower.Start(this);
        WindowChrome.Install();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Startup?.Invoke(desktop);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
