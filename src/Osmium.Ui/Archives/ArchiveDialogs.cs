using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Core.Archives;
using Osmium.Core.Container;
using Osmium.Core.Text;
using Osmium.Desktop.Archives;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Archives;

/// <summary>Text pieces the archive dialogs share.</summary>
internal static class DialogParts
{
    /// <summary>"Extract" in the heading face followed by a name from the file system in UserText.</summary>
    public static TextBlock Heading(string words, string name)
    {
        var t = new TextBlock { Classes = { "heading" }, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 };
        t.Inlines!.Add(new Run(words + " "));
        var user = new Run(DisplayText.Escape(name));
        user.Bind(TextElement.FontFamilyProperty, t.GetResourceObservable("FontUserText"));
        t.Inlines.Add(user);
        AutomationProperties.SetName(t, words + " " + name);
        return t;
    }

    public static TextBlock Caption(string text) => new() { Text = text, Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 };

    public static TextBlock Spec(string text) => new() { Text = text.ToUpperInvariant(), Classes = { "spec" } };
}

/// <summary>
/// The Extract dialog: where the files go (a box and Browse…), whether they go into a folder named after the archive,
/// whether existing files are replaced (and what happens to them), and what will be extracted. Extract is the primary
/// button; Esc cancels.
/// </summary>
[LayoutStrict]
public sealed class ExtractDialog : ThemedDialog
{
    private readonly TextBox _destination = new() { MinWidth = 360, PlaceholderText = "Folder to extract to" };
    private readonly CheckBox _subfolder = new();
    private readonly CheckBox _replace = new() { Content = "Replace existing files" };
    private readonly TextBlock _replaceNote = DialogParts.Caption("");
    private readonly Button _extract;

    /// <param name="archive">The archive's path.</param>
    /// <param name="destination">The folder suggested (next to the archive).</param>
    /// <param name="summary">"1,204 files, 48.2 MB" or the selection's summary.</param>
    /// <param name="subfolder">Whether the folder named after the archive is on at first (Extract all: yes).</param>
    public ExtractDialog(string archive, string destination, string summary, bool subfolder)
    {
        Title = "Extract";
        Stem = ArchiveSources.StemOf(archive);
        _destination.Text = destination;
        AutomationProperties.SetName(_destination, "Destination folder");
        _subfolder.Content = $"Put the files in a folder named '{DisplayText.Escape(Stem)}'";
        _subfolder.IsChecked = subfolder;
        var browse = new Button { Content = "Browse…", Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += async (_, _) =>
        {
            if (await Ui.PickFolderAsync("Extract to") is { } folder) _destination.Text = folder;
        };
        var row = new DockPanel { Children = { browse, _destination } };
        DockPanel.SetDock(browse, Dock.Right);
        _replace.IsCheckedChanged += (_, _) => UpdateNote();
        _destination.TextChanged += (_, _) => { UpdateNote(); _extract!.IsEnabled = !string.IsNullOrWhiteSpace(_destination.Text); };
        Body = new StackPanel
        {
            Spacing = 12, Width = 520,
            Children =
            {
                DialogParts.Heading("Extract", Path.GetFileName(archive)),
                new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "Destination", Classes = { "strong" } }, row } },
                _subfolder, _replace, _replaceNote,
                DialogParts.Caption(summary),
            },
        };
        AddButton("Cancel", () => Close(), isCancel: true);
        _extract = AddButton("Extract", () => { Accepted = true; Close(); }, isDefault: true, primary: true);
        UpdateNote();
    }

    public string Stem { get; }
    public bool Accepted { get; private set; }
    public string Destination => _destination.Text?.Trim() ?? "";
    public bool IntoSubfolder => _subfolder.IsChecked == true;
    public bool Replace => _replace.IsChecked == true;

    /// <summary>Tests: set the answers as a user would and accept.</summary>
    internal void Accept(string destination, bool subfolder, bool replace)
    {
        _destination.Text = destination;
        _subfolder.IsChecked = subfolder;
        _replace.IsChecked = replace;
        Accepted = true;
    }

    internal string ReplaceNote => _replaceNote.Text ?? "";

    private void UpdateNote()
    {
        _replaceNote.IsVisible = Replace;
        _replaceNote.Text = HasRecycleBin(Destination)
            ? "Replaced files go to the Recycle Bin."
            : "This drive has no Recycle Bin: replaced files are deleted.";
    }

    /// <summary>A fixed drive has a Recycle Bin; removable, network and unknown drives do not.</summary>
    internal static bool HasRecycleBin(string folder)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(folder));
            return root is { Length: > 0 } && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    /// <summary>The folder the job writes to: the destination, or a uniquely named folder inside it.</summary>
    public string Output => IntoSubfolder ? ExtractDestination.Unique(Destination, Stem) : Destination;
}

/// <summary>
/// A page operation's progress (opening a file, recovering files): a spec line, a meter (indeterminate while the total
/// is unknown), one line of text and Cancel. Closing it by Esc or Cancel cancels the operation.
/// </summary>
[LayoutStrict]
public sealed class OperationDialog : ThemedDialog
{
    private readonly Meter _meter = new() { Width = 420 };
    private readonly TextBlock _text = new() { Classes = { "user" }, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
    private readonly TextBlock _detail = new() { Classes = { "caption", "num" } };
    private readonly CancellationTokenSource _cancel = new();
    private bool _done;

    public OperationDialog(string spec, string text)
    {
        Title = "Osmium";
        _text.Text = text;
        Body = new StackPanel { Spacing = 10, Width = 420, Children = { DialogParts.Spec(spec), _meter, _text, _detail } };
        AutomationProperties.SetName(_meter, "Progress");
        AddButton("Cancel", Cancel, isCancel: true, isDefault: true);
        Closing += (_, _) => { if (!_done) _cancel.Cancel(); };
    }

    public CancellationToken Token => _cancel.Token;

    /// <summary>Shows progress: a fraction, or null with "N MB read so far" while the total is unknown.</summary>
    public void Report(double? fraction, string detail)
    {
        _meter.Value = fraction;
        _detail.Text = detail;
    }

    public void Cancel()
    {
        _cancel.Cancel();
        Finish();
    }

    /// <summary>Closes the dialog without cancelling (the operation ended).</summary>
    public void Finish()
    {
        _done = true;
        Close();
    }

    /// <summary>Tests and the self-test: a frozen state for its picture.</summary>
    internal void Freeze(double fraction, string detail) => Report(fraction, detail);

    internal Meter Meter => _meter;
}

/// <summary>What Recover files found: tiles, the files that were lost, the details, and the folder and report.</summary>
[LayoutStrict]
public sealed class RecoverDialog : ThemedDialog
{
    public RecoverDialog(SalvageResult r)
    {
        Title = "Recover files";
        var tiles = new StatTiles
        {
            Tiles =
            {
                new StatTile { Value = $"{r.FilesRecovered:N0} of {r.FilesTotal:N0}", Label = "Recovered", Caption = r.Complete ? "every file" : "files" },
                new StatTile { Value = Amounts.Size(r.BytesRecovered), Label = "Size" },
                new StatTile { Value = $"{r.BlocksVerified:N0} of {r.Blocks.Count:N0}", Label = "Blocks verified" },
            },
        };
        var body = new StackPanel { Spacing = 12, Width = 560, Children = { DialogParts.Heading("Recovered from", Path.GetFileName(r.ArchivePath)), tiles } };
        if (r.Refused is { } refused) body.Children.Add(new Banner { Kind = BannerKind.Error, Text = DisplayText.Message(refused) });
        if (r.Lost.Count > 0)
        {
            body.Children.Add(new TextBlock { Text = $"Lost ({r.Lost.Count:N0})", Classes = { "strong" } });
            var lost = new StackPanel { Spacing = 2 };
            foreach (var l in r.Lost.Take(20))
                lost.Children.Add(new TextBlock { Text = $"{DisplayText.Escape(l.Path)}: {DisplayText.Message(l.Reason)}", Classes = { "user" }, TextWrapping = TextWrapping.Wrap });
            if (r.Lost.Count > 20) lost.Children.Add(DialogParts.Caption($"and {r.Lost.Count - 20:N0} more in the report"));
            body.Children.Add(lost);
        }
        var details = new TextBlock { Text = string.Join(Environment.NewLine, r.Summary().Select(DisplayText.Message)), Classes = { "mono" }, TextWrapping = TextWrapping.Wrap };
        var box = new Border { Padding = new Thickness(12), CornerRadius = new CornerRadius(6), Child = new ScrollViewer { MaxHeight = 200, Content = details } };
        box.Bind(Border.BackgroundProperty, box.GetResourceObservable(Tokens.Code));
        body.Children.Add(new Expander { Header = "Details", Content = box, IsExpanded = false, HorizontalAlignment = HorizontalAlignment.Stretch });
        Body = body;
        AddButton("Open folder", () => ShellLaunch.Open(r.Destination));
        if (r.ReportPath is { } report) AddButton("Open report", () => ShellLaunch.Open(report));
        AddButton("Close", () => Close(), isDefault: true, isCancel: true, primary: true);
    }
}

/// <summary>Details… : the archive's tiles (files, sizes, ratio, method) and its properties, each value escaped.</summary>
[LayoutStrict]
public sealed class ArchiveDetailsDialog : ThemedDialog
{
    internal ArchiveDetailsDialog(ShownArchive s)
    {
        Title = "Details";
        var f = ArchiveFacts.Of(s);
        var tiles = new StatTiles
        {
            Tiles =
            {
                new StatTile { Value = s.Tree.FileTotal.ToString("N0", System.Globalization.CultureInfo.InvariantCulture), Label = "Files", Caption = f.FolderCaption },
                new StatTile { Value = f.Original, Label = "Original size" },
                new StatTile { Value = f.ArchiveSize, Label = "Archive size", Caption = f.RatioText is { } r ? r + " of the original" : null, Bar = f.Bar },
                new StatTile { Value = f.Method, Label = "Method", Caption = f.MethodCaption },
            },
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 16, RowSpacing = 4 };
        int row = 0;
        foreach (var d in s.Details)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var label = new TextBlock { Text = d.Label, Classes = { "caption" } };
            var value = new TextBlock { Text = DisplayText.Escape(d.Value, DisplayText.MetadataMax), Classes = { "user" }, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(label, row);
            Grid.SetRow(value, row);
            Grid.SetColumn(value, 1);
            grid.Children.Add(label);
            grid.Children.Add(value);
            row++;
        }
        Body = new StackPanel
        {
            Spacing = 16, Width = 720,
            Children = { DialogParts.Heading("Details of", s.Name), tiles, new ScrollViewer { MaxHeight = 260, Content = grid } },
        };
        AddButton("Close", () => Close(), isDefault: true, isCancel: true, primary: true);
    }
}

/// <summary>The files opened from archives and changed since: each with its archive and Show in folder; Save copies…
/// saves them all into a folder the user picks (never replacing a file).</summary>
[LayoutStrict]
public sealed class ChangedCopiesDialog : ThemedDialog
{
    public ChangedCopiesDialog(IReadOnlyList<ChangedFile> changed, Func<Task> saveAll)
    {
        Title = "Changed copies";
        var list = new StackPanel { Spacing = 8 };
        foreach (var c in changed)
        {
            var show = new Button { Content = "Show in folder", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            AutomationProperties.SetName(show, "Show " + c.Name + " in its folder");
            string folder = Path.GetDirectoryName(c.Path) ?? "";
            show.Click += (_, _) => ShellLaunch.Open(folder);
            var words = new StackPanel
            {
                Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = DisplayText.Escape(c.Name), Classes = { "user" }, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    DialogParts.Caption("from " + DisplayText.Escape(c.Archive) + (c.Encrypted ? " · not encrypted" : "")),
                },
            };
            var line = new DockPanel { Children = { show, words } };
            DockPanel.SetDock(show, Dock.Right);
            list.Children.Add(line);
        }
        Body = new StackPanel
        {
            Spacing = 12, Width = 520,
            Children =
            {
                new TextBlock { Text = ChangedCopies.Message(changed), TextWrapping = TextWrapping.Wrap },
                new ScrollViewer { MaxHeight = 320, Content = list },
            },
        };
        AddButton("Save copies…", async () => { await saveAll(); Close(); });
        AddButton("Close", () => Close(), isDefault: true, isCancel: true, primary: true);
    }
}
