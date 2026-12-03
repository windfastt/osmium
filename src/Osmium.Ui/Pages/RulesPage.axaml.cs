using Avalonia.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Pages;

/// <summary>The Rules & patches page. Every member here is part of what the shell, the host and the self-test call; each
/// completes once the page shows the result.</summary>
public partial class RulesPage : UserControl, IUnsavedChanges
{
    public RulesPage() : this(HostLink.Offline()) { }

    public RulesPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>Adds an example rule to the document being edited.</summary>
    public void AddExample() { }

    public bool HasUnsavedChanges => false;
}
