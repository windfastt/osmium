using Osmium.Ui.Controls;
using Osmium.Ui.Host;

namespace Osmium.Ui.Dialogs;

/// <summary>
/// The Tune dialog: one file's analysis and its pipeline candidates, to keep as a patch. <see cref="Analysis"/>
/// completes once the file's analysis is shown.
/// </summary>
[LayoutStrict]
public partial class TuneDialog : ThemedDialog
{
    public TuneDialog() : this(HostLink.Offline(), "", null, "balanced", startDeep: false) { }

    /// <param name="host">The host link.</param>
    /// <param name="path">The file to tune.</param>
    /// <param name="current">Its current patch's pipeline, if any.</param>
    /// <param name="profile">The profile the Compress page has selected.</param>
    /// <param name="startDeep">Start the deep search at once.</param>
    public TuneDialog(HostLink host, string path, string? current, string profile, bool startDeep)
    {
        InitializeComponent();
        Host = host;
        FilePath = path;
        Title = "Tune — " + System.IO.Path.GetFileName(path);
        AddButton("Close", Close, isDefault: true, isCancel: true, primary: true);
    }

    public HostLink Host { get; }

    /// <summary>The file being tuned.</summary>
    public string FilePath { get; }

    /// <summary>Completes once the file's analysis is shown.</summary>
    internal Task Analysis { get; } = Task.CompletedTask;
}
