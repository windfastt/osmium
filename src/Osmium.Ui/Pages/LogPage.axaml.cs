using Avalonia.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Pages;

/// <summary>The Log page. Every member here is part of what the shell, the host and the self-test call; each
/// completes once the page shows the result.</summary>
public partial class LogPage : UserControl, IPage
{
    public LogPage() : this(HostLink.Offline()) { }

    public LogPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>Called each time the page is shown.</summary>
    public void Activated() { }
}
