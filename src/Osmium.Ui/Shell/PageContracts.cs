namespace Osmium.Ui.Shell;

/// <summary>The pages' names, which are also their navigation labels, in navigation order (Ctrl+1…8).</summary>
public static class PageNames
{
    public const string Compress = "Compress", Jobs = "Jobs", Archives = "Archives", Lab = "Lab", Rules = "Rules",
        Cluster = "Cluster", Settings = "Settings", Log = "Log";

    /// <summary>Every page, in navigation order; Settings and Log sit in the rail's bottom group.</summary>
    public static IReadOnlyList<string> All { get; } = [Compress, Jobs, Archives, Lab, Rules, Cluster, Settings, Log];
}

/// <summary>A page that takes files dropped on the window (the shell routes a drop to the current page).</summary>
public interface IFileDropTarget
{
    /// <summary>Whether the page takes these paths now (the drag shows a highlight only if so).</summary>
    bool CanDrop(IReadOnlyList<string> paths);

    /// <summary>Takes the dropped paths (absolute file or folder paths).</summary>
    void Drop(IReadOnlyList<string> paths);
}

/// <summary>A page that can hold edits that are not saved; asked before the window closes and before Osmium exits.</summary>
public interface IUnsavedChanges
{
    bool HasUnsavedChanges { get; }
}

/// <summary>A page whose work stops when the window closes (a Lab run).</summary>
public interface IStopsOnClose
{
    /// <summary>The name of the work that runs now ("The Lab run"), or null when nothing runs.</summary>
    string? RunningOperation { get; }
}

/// <summary>A page that wants to know each time it is shown.</summary>
public interface IPage
{
    /// <summary>Called on the UI thread every time the page is shown.</summary>
    void Activated();
}
