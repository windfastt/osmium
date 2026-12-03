using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Osmium.Ui.Controls;

namespace Osmium.Ui.Kit;

/// <summary>A button whose pointer, press and focus states can be shown without a pointer (the specimen only).</summary>
internal sealed class SpecimenButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>Sets a pseudo-class such as ":pointerover", ":pressed" or ":focus-visible".</summary>
    public SpecimenButton Show(string pseudoClass)
    {
        PseudoClasses.Set(pseudoClass, true);
        return this;
    }
}

/// <summary>
/// Every kit component and state in one view, for the screenshot rounds and the headless tests: the type ramp, buttons
/// in each state, segmented choice, tags, banners, meters, stat tiles, empty states, inputs, a list and the icons, plus
/// one row of button words in Instrument Sans Body and in static Segoe UI so the two can be compared. <see cref="Part"/>
/// 1 and 2 split it in two halves for captures taller than a screen; 0 shows all.
/// </summary>
internal sealed class Specimen : UserControl
{
    public Specimen(int part = 0)
    {
        Part = part;
        var stack = new StackPanel { Spacing = 16, Margin = new Thickness(24, 20, 24, 16), MaxWidth = 992, HorizontalAlignment = HorizontalAlignment.Left };
        stack.Children.Add(new PageHeader { Spec = "Kit · every component and state", Title = "Specimen", Lede = "The product page's look, part by part, in the window." });
        if (part is 0 or 1)
        {
            stack.Children.Add(Section("Type", TypeRamp()));
            stack.Children.Add(Section("Buttons", Buttons()));
            stack.Children.Add(Section("Button words: Instrument Sans Body and Segoe UI", ButtonFaces()));
            stack.Children.Add(Section("Segmented choice, tags", SegmentsAndTags()));
            stack.Children.Add(Section("Banners", Banners()));
        }
        if (part is 0 or 2)
        {
            stack.Children.Add(Section("Meters", Meters()));
            stack.Children.Add(Section("Stat tiles", Tiles()));
            stack.Children.Add(Section("Empty states", EmptyStates()));
            stack.Children.Add(Section("Inputs and a list", Inputs()));
            stack.Children.Add(Section("Icons", Icons()));
        }
        Content = new ScrollViewer { Content = stack };
    }

    public int Part { get; }

    private static Card Section(string heading, Control content) => new() { Header = heading, Content = content };

    private static StackPanel Column(params Control[] children)
    {
        var s = new StackPanel { Spacing = 8 };
        s.Children.AddRange(children);
        return s;
    }

    private static WrapPanel Row(params Control[] children)
    {
        var w = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 12, LineSpacing = 12 };
        w.Children.AddRange(children);
        return w;
    }

    private static Control TypeRamp()
    {
        (string Role, string Class, string Sample)[] roles =
        [
            ("Title", "title", "Compress"), ("CardHeading", "heading", "Pipeline per file"), ("Spec", "spec", "12 FILES · 3.4 GB · MAX"),
            ("Number", "number", "29.4 %"), ("Lede", "lede", "Drop files or folders here. Osmium picks a pipeline for each."),
            ("Body", "body", "Every extracted file is verified against its stored hash."),
            ("BodyStrong", "strong", "Verified, nothing changed."), ("Caption", "caption", "Idle · Profile: Balanced · Worker: off"),
            ("UserText", "user", "Bericht für März — 報告書.osa"), ("Mono", "mono", "text+cm(mem=24,models=1599)"),
        ];
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("140,*"), RowSpacing = 8 };
        for (int i = 0; i < roles.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var name = new TextBlock { Text = roles[i].Role, Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center };
            var sample = new TextBlock { Text = roles[i].Sample, Classes = { roles[i].Class }, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(name, i);
            Grid.SetRow(sample, i);
            Grid.SetColumn(sample, 1);
            grid.Children.Add(name);
            grid.Children.Add(sample);
        }
        return grid;
    }

    private static Control Buttons()
    {
        SpecimenButton B(string text, bool primary = false)
        {
            var b = new SpecimenButton { Content = text };
            if (primary) b.Classes.Add("primary");
            return b;
        }
        Control States(bool primary)
        {
            var disabled = B("Disabled", primary);
            disabled.IsEnabled = false;
            var def = B("Default", primary);
            def.IsDefault = true;
            var large = B("Compress", primary);
            large.Classes.Add("large");
            return Row(B("Normal", primary), B("Hover", primary).Show(":pointerover"), B("Pressed", primary).Show(":pressed"),
                B("Focused", primary).Show(":focus-visible"), disabled, def, large);
        }
        return Column(new TextBlock { Text = "Ghost", Classes = { "caption" } }, States(false),
            new TextBlock { Text = "Primary", Classes = { "caption" } }, States(true));
    }

    private static Control ButtonFaces()
    {
        Control Words(FontFamily? face)
        {
            var row = Row(new Button { Content = "Compress" }, new Button { Content = "Extract here" }, new Button { Content = "Open archive" },
                new Button { Content = "Settings" }, new Button { Content = "Keep editing", Classes = { "primary" } });
            if (face is not null) foreach (var b in row.Children.OfType<Button>()) b.FontFamily = face;
            return row;
        }
        return Column(new TextBlock { Text = "Instrument Sans Body", Classes = { "caption" } }, Words(null),
            new TextBlock { Text = "Segoe UI (static)", Classes = { "caption" } }, Words(new FontFamily("Segoe UI")));
    }

    private static Control SegmentsAndTags()
    {
        var seg = new SegmentedChoice { Items = ["Fast", "Balanced", "Max", "Ultra"], SelectedIndex = 1 };
        AutomationProperties.SetName(seg, "Profile");
        return Column(seg, Row(Enum.GetValues<TagKind>().Select(k => (Control)new Tag { Text = k.ToString(), Kind = k }).ToArray()));
    }

    private static Control Banners() => Column(
        new Banner { Kind = BannerKind.Info, Text = "Osmium keeps the originals until the archive has been checked." },
        new Banner { Kind = BannerKind.Warning, Text = "Two files were left in place because they changed while being compressed.", ActionText = "Show" },
        new Banner { Kind = BannerKind.Error, Text = "Osmium stopped running in the notification area. Jobs, settings and Explorer commands wait until it runs again.", ActionText = "Start Osmium" },
        new Banner { Kind = BannerKind.Success, Text = "Verified: every file matches its stored hash." });

    private static Control Meters()
    {
        var rows = Enum.GetValues<MeterState>().Select(s => (Control)Column(
            new TextBlock { Text = s.ToString(), Classes = { "caption" } }, new Meter { Value = 0.35, State = s, Width = 320, HorizontalAlignment = HorizontalAlignment.Left })).ToList();
        rows.Add(Column(new TextBlock { Text = "Working (no value)", Classes = { "caption" } }, new Meter { Value = null, Width = 320, HorizontalAlignment = HorizontalAlignment.Left }));
        return Column(rows.ToArray());
    }

    private static Control Tiles() => new StatTiles
    {
        Tiles =
        {
            new StatTile { Value = "3.4 GB", Label = "Input", Caption = "12 files" },
            new StatTile { Value = "1.0 GB", Label = "Archive", Caption = "29.4 % of the input", Bar = 0.294 },
            new StatTile { Value = "2 min 10 s", Label = "Time", Caption = "26 MB/s", Updating = true },
        },
    };

    private static Control EmptyStates() => Row(
        new Card { Width = 440, Height = 220, Content = new EmptyState { Glyph = "Folder", Title = "No files yet", Hint = "Drop files or folders here, or add them with Add files.", ActionText = "Add files" } },
        new Card { Width = 440, Height = 220, Content = new EmptyState { Glyph = "Folder", Title = "No files yet", HighlightTitle = "Release to add 3 items", Highlight = true } });

    private static Control Inputs()
    {
        var name = new TextBox { PlaceholderText = "Archive name", Width = 280 };
        AutomationProperties.SetName(name, "Archive name");
        var secret = new SecretBox { PlaceholderText = "Password", Width = 280, Text = "correct horse" };
        AutomationProperties.SetName(secret, "Password");
        var list = new OsmiumList
        {
            Height = 150,
            Columns =
            [
                new OsmiumListColumn<(string Name, long Size)>("Name", r => r.Name, (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase), ColumnClass.Flex),
                new OsmiumListColumn<(string Name, long Size)>("Size", r => Desktop.Tray.TrayText.Bytes(r.Size), (a, b) => a.Size.CompareTo(b.Size), ColumnClass.Number, 110),
            ],
            ItemsSource = new List<(string, long)> { ("notes.txt", 204_800), ("measurements.csv", 307_200), ("gradient.bmp", 360_054), ("tone.wav", 352_844) },
        };
        list.SelectedItem = list.Rows[1];
        list.ListName = "Sample files";
        var docs = new OsmiumTreeNode("docs") { Children = { new OsmiumTreeNode("2025"), new OsmiumTreeNode("2026") { Children = { new OsmiumTreeNode("reports") } } } };
        var tree = new OsmiumTree { Height = 150, Width = 260, Margin = new Thickness(0, 0, 16, 0), [DockPanel.DockProperty] = Dock.Left, TreeName = "Folders", Roots = [docs, new OsmiumTreeNode("media"), new OsmiumTreeNode("README.md", glyph: "File")] };
        tree.SelectedNode = docs.Children[1].Children[0];
        var combo = new ComboBox { ItemsSource = new[] { "Balanced", "Max" }, SelectedIndex = 0, Width = 160 };
        AutomationProperties.SetName(combo, "Profile");
        return Column(Row(name, secret, new CheckBox { Content = "Encrypt" }, combo),
            new DockPanel { Children = { tree, list } });
    }

    private static Control Icons() =>
        Row(Controls.Icon.Names.Select(n => (Control)Column(
            new Controls.Icon { Kind = n, Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Center },
            new TextBlock { Text = n, Classes = { "caption" }, HorizontalAlignment = HorizontalAlignment.Center })).ToArray());
}
