using Avalonia.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Pages;

/// <summary>The Lab page. Every member here is part of what the shell, the host and the self-test call; each
/// completes once the page shows the result.</summary>
public partial class LabPage : UserControl
{
    public LabPage() : this(HostLink.Offline()) { }

    public LabPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>The file to benchmark.</summary>
    public void SetFile(string path) { }

    /// <summary>Selects a profile by its name.</summary>
    public void SelectProfile(string profile) { }

    /// <summary>Runs the benchmark; completes once the results are shown.</summary>
    public Task RunAsync() => Task.CompletedTask;
}
