using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Core.Text;
using Osmium.Desktop.Archives;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Archives;

/// <summary>
/// Where the browser is inside the archive: the archive's name, then each folder as a link-style button ("Go to
/// docs"), separated by '›'. When the bar is too narrow the leading folders fold into a '…' button whose menu lists
/// them. Names come from the archive: escaped, in UserText.
/// </summary>
public sealed class PathBar : UserControl
{
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
    private string _archiveName = "";
    private IReadOnlyList<ArchiveFolder> _chain = [];
    private ArchiveFolder? _root;
    private double _lastWidth = -1;

    public PathBar()
    {
        Content = _row;
        ClipToBounds = true;
        MinHeight = 32;
        AutomationProperties.SetName(this, "Path in the archive");
    }

    /// <summary>A segment was chosen.</summary>
    public event EventHandler<ArchiveFolder>? Navigate;

    /// <summary>The segments shown now, first to last ("…" when folded), for tests and the probe.</summary>
    public IReadOnlyList<string> Shown => _row.Children.OfType<Button>().Select(b => AutomationProperties.GetName(b) ?? "").ToList();

    /// <summary>Whether leading segments are folded into '…'.</summary>
    public bool Folded { get; private set; }

    public void Show(string archiveName, ArchiveFolder root, ArchiveFolder folder)
    {
        _archiveName = archiveName;
        _root = root;
        _chain = folder.Chain();
        Rebuild(Bounds.Width);
    }

    public void Clear()
    {
        _root = null;
        _chain = [];
        _row.Children.Clear();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (Math.Abs(e.NewSize.Width - _lastWidth) > 0.5) Rebuild(e.NewSize.Width);
    }

    private Button Segment(string text, ArchiveFolder target, bool current)
    {
        var words = new TextBlock { Text = text, Classes = { "user" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 240 };
        words.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(current ? Tokens.Text : Tokens.AccentInk));
        var b = new Button { Content = words, Classes = { "flat" }, Padding = new Thickness(6, 0), MinHeight = 28, MinWidth = 24, Background = Brushes.Transparent };
        AutomationProperties.SetName(b, "Go to " + text);
        ToolTip.SetTip(b, text);
        b.Click += (_, _) => Navigate?.Invoke(this, target);
        return b;
    }

    private TextBlock Separator()
    {
        var t = new TextBlock { Text = "›", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0) };
        t.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(Tokens.Muted));
        return t;
    }

    private void Rebuild(double width)
    {
        _lastWidth = width;
        _row.Children.Clear();
        if (_root is null) return;
        var segments = new List<(string Text, ArchiveFolder Target)> { (DisplayText.Escape(_archiveName), _root) };
        foreach (var f in _chain) segments.Add((DisplayText.Escape(f.Name), f));
        var buttons = segments.Select((s, i) => Segment(s.Text, s.Target, i == segments.Count - 1)).ToList();
        // Keep the archive's name and as many trailing folders as fit; fold the rest into "…".
        double available = width > 0 ? width : double.PositiveInfinity, sep = 16, ellipsis = 36;
        foreach (var b in buttons) b.Measure(Size.Infinity);
        double total = buttons.Sum(b => b.DesiredSize.Width) + sep * (buttons.Count - 1);
        int firstShown = 1;
        Folded = false;
        if (total > available && buttons.Count > 2)
        {
            Folded = true;
            double used = buttons[0].DesiredSize.Width + ellipsis + 2 * sep;
            firstShown = buttons.Count - 1;
            used += buttons[^1].DesiredSize.Width;
            while (firstShown - 1 >= 1 && used + buttons[firstShown - 1].DesiredSize.Width + sep <= available)
            {
                firstShown--;
                used += buttons[firstShown].DesiredSize.Width + sep;
            }
            if (firstShown == 1) Folded = false;
        }
        _row.Children.Add(buttons[0]);
        if (Folded)
        {
            _row.Children.Add(Separator());
            var menu = new MenuFlyout();
            for (int i = 1; i < firstShown; i++)
            {
                var target = segments[i].Target;
                var item = new MenuItem { Header = segments[i].Text };
                item.Click += (_, _) => Navigate?.Invoke(this, target);
                menu.Items.Add(item);
            }
            var more = new Button { Content = "…", Classes = { "flat" }, Padding = new Thickness(6, 0), MinHeight = 28, MinWidth = 24, Flyout = menu };
            AutomationProperties.SetName(more, "More folders");
            ToolTip.SetTip(more, "More folders");
            _row.Children.Add(more);
        }
        for (int i = firstShown; i < buttons.Count; i++)
        {
            _row.Children.Add(Separator());
            _row.Children.Add(buttons[i]);
        }
    }
}
