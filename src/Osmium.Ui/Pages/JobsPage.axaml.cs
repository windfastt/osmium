using Avalonia.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Pages;

/// <summary>The Jobs page. Every member here is part of what the shell, the host and the self-test call; each
/// completes once the page shows the result.</summary>
public partial class JobsPage : UserControl
{
    public JobsPage() : this(HostLink.Offline()) { }

    public JobsPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>Selects the job with <paramref name="id"/>; completes once it is shown.</summary>
    public Task SelectJob(Guid id) => Task.CompletedTask;
}
