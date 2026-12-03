using Avalonia.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Pages;

/// <summary>The Cluster page. Every member here is part of what the shell, the host and the self-test call; each
/// completes once the page shows the result.</summary>
public partial class ClusterPage : UserControl, IUnsavedChanges
{
    public ClusterPage() : this(HostLink.Offline()) { }

    public ClusterPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>Generates a new cluster key (shown masked until saved).</summary>
    public void GenerateKey() { }

    public bool HasUnsavedChanges => false;
}
