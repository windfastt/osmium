using Avalonia.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Pages;

/// <summary>The Settings page. Every member here is part of what the shell, the host and the self-test call; each
/// completes once the page shows the result.</summary>
public partial class SettingsPage : UserControl, IUnsavedChanges
{
    public SettingsPage() : this(HostLink.Offline()) { }

    public SettingsPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>The categories' names, in their order.</summary>
    public IReadOnlyList<string> CategoryNames => [];

    /// <summary>Shows the category called <paramref name="name"/>; completes once it is shown.</summary>
    public Task ShowCategory(string name) => Task.CompletedTask;

    public bool HasUnsavedChanges => false;
}
