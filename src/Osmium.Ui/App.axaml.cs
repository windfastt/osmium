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
    public HostLink Host { get; internal set; } = HostLink.Offline();

    /// <summary>The running application (null before Avalonia has started).</summary>
    public static App? Instance => Current as App;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Tokens.Install(Resources);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        base.OnFrameworkInitializationCompleted();
    }
}
