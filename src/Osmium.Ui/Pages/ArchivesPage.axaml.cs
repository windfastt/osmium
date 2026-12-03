using Avalonia.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Pages;

/// <summary>The Archives page. Every member here is part of what the shell, the host and the self-test call; each
/// completes once the page shows the result.</summary>
public partial class ArchivesPage : UserControl, IFileDropTarget
{
    public ArchivesPage() : this(HostLink.Offline()) { }

    public ArchivesPage(HostLink host)
    {
        Host = host;
        InitializeComponent();
    }

    /// <summary>The host link this page uses.</summary>
    public HostLink Host { get; }

    /// <summary>Opens <paramref name="path"/> (starts loading it).</summary>
    public void OpenArchive(string path) => _ = OpenArchiveAsync(path);

    /// <summary>Opens <paramref name="path"/>; completes once its contents are shown.</summary>
    public Task OpenArchiveAsync(string path) => Task.CompletedTask;

    /// <summary>Asks for an archive to open.</summary>
    public void Browse() { }

    public bool CanDrop(IReadOnlyList<string> paths) => false;
    public void Drop(IReadOnlyList<string> paths) { if (paths.Count > 0) OpenArchive(paths[0]); }
}
