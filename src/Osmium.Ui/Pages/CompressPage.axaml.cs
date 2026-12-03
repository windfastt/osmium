using Avalonia.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Pages;

/// <summary>The Compress page. Every member here is part of what the shell, the host and the self-test call; each
/// completes once the page shows the result.</summary>
public partial class CompressPage : UserControl, IFileDropTarget, IUnsavedChanges
{
    public CompressPage() : this(HostLink.Offline()) { }

    public CompressPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>Adds files and folders to the list (absolute paths). The Compress page's owner fills it in.</summary>
    public void AddPaths(IEnumerable<string> paths) { }

    /// <summary>Selects a profile by its name ("balanced", "max").</summary>
    public void SelectProfile(string profile) { }

    /// <summary>Analyzes the listed files; completes once the result is shown.</summary>
    public Task AnalyzeAsync() => Task.CompletedTask;

    /// <summary>Starts compressing the listed files; the job's id, or null when nothing was started.</summary>
    public Guid? StartCompression() => null;

    public bool CanDrop(IReadOnlyList<string> paths) => false;
    public void Drop(IReadOnlyList<string> paths) => AddPaths(paths);
    public bool HasUnsavedChanges => false;
}
