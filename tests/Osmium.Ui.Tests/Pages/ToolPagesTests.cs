using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Osmium.Core.Codecs.Native;
using Osmium.Core.Planning;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Samples;
using Osmium.Desktop.Settings;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Host;
using Osmium.Ui.Pages;
using Osmium.Ui.Pages.Parts;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Tests.Pages;

/// <summary>The Lab, Rules and Cluster pages and the Tune dialog: renders, one run at a time, and edits that are never
/// hidden or dropped.</summary>
[Collection(nameof(Shell.ShellTests))]
public class ToolPagesTests
{
    public static TheoryData<string> Themes => new() { "light", "dark" };

    private static string Samples()
    {
        string dir = Path.Combine(Path.GetTempPath(), "osmium-page-tests-" + Environment.ProcessId);
        if (!File.Exists(Path.Combine(dir, SampleFiles.Tone))) SampleFiles.Write(dir);
        return dir;
    }

    private static string Tone => Path.Combine(Samples(), SampleFiles.Tone);

    // ------------------------------------------------------------------ renders

    [Theory]
    [MemberData(nameof(Themes))]
    public Task ThePagesRenderCleanAtBothSizes(string theme) => Headless.Run(async () =>
    {
        foreach (var (width, height, suffix) in PageShots.Sizes)
        {
            var w = PageShots.Open(PageNames.Rules, width, height, theme);
            var rules = w.Page<RulesPage>(PageNames.Rules);
            await rules.FirstLoad;
            PageShots.ShootClean(w, "page-rules-empty" + suffix);
            rules.AddExample();
            PageShots.Pump();
            PageShots.ShootClean(w, "page-rules" + suffix);

            w.Navigate(PageNames.Cluster);
            w.Page<ClusterPage>(PageNames.Cluster).GenerateKey();
            PageShots.ShootClean(w, "page-cluster" + suffix);

            w.Navigate(PageNames.Lab);
            PageShots.ShootClean(w, "page-lab-empty" + suffix);
            w.Close();
        }
    });

    [Theory]
    [InlineData("light", 1.0)]
    [InlineData("dark", 1.0)]
    [InlineData("light", 1.5)]
    [InlineData("light", 2.0)]
    public Task TheLabShowsItsResults(string theme, double scale) => Headless.Run(async () =>
    {
        var w = PageShots.Open(PageNames.Lab, theme: theme, scale: scale);
        var lab = w.Page<LabPage>(PageNames.Lab);
        lab.SetFile(Tone);
        lab.SelectProfile("max");
        var run = lab.RunAsync();
        Assert.Same(run, lab.RunAsync()); // one run at a time
        Assert.False(lab.RunButton.IsEnabled);
        await PageShots.Until(() => run.IsCompleted, 120_000);
        Assert.NotEmpty(lab.Results);
        Assert.All(lab.List.Rows.Cast<LabPage.LabRow>(), r => Assert.Contains(" ", Desktop.Tray.TrayText.Bytes(r.Size)));
        Assert.False(string.IsNullOrEmpty(lab.SmallestTile.Value));
        Assert.True(lab.SaveBestButton.IsEnabled == false); // offline: nothing can be saved
        Assert.Single(lab.Results, r => r.Smallest);
        PageShots.ShootClean(w, "page-lab");
        if (scale == 1.0 && theme == "light")
        {
            w.Width = 900; w.Height = 600;
            PageShots.ShootClean(w, "page-lab-narrow");
        }
        w.Close();
    });

    /// <summary>The Lab compresses with the encoders the jobs use: before its first candidate it asks the tray process
    /// once, and with Use only the built-in encoders on, the built-in encoders are chosen for the window process.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TheLabUsesTheEncodersTheJobsUse(bool builtInOnly) => Headless.Run(async () =>
    {
        string dir = TestFolder.Create("osm-lab-encoders-");
        var configured = new List<(EncoderMode Mode, string Reason)>();
        try
        {
            var settings = new OsmiumSettings();
            settings.Compression.BuiltInEncodersOnly = builtInOnly;
            var fake = new FakeHost(settings);
            var encoders = new WindowEncoders(new EncoderChoice(Path.Combine(dir, "encoding-window.state"), () => false,
                (mode, reason) => configured.Add((mode, reason)), (_, _) => false));
            fake.Link.Encoders = encoders;
            var w = PageShots.Open(PageNames.Lab, host: fake.Link);
            var lab = w.Page<LabPage>(PageNames.Lab);
            lab.SetFile(Tone);
            lab.SelectProfile("max");
            var run = lab.RunAsync();
            await PageShots.Until(() => run.IsCompleted, 120_000);
            Assert.NotEmpty(lab.Results);
            Assert.Equal(1, fake.Count<EncodersRequest>());
            if (builtInOnly) Assert.Equal([(EncoderMode.Managed, EncoderChoice.SettingReason)], configured);
            else Assert.Empty(configured);
            await encoders.ChooseAsync(fake.Link); // chosen once for the process
            Assert.Equal(1, fake.Count<EncodersRequest>());
            w.Close();
        }
        finally
        {
            NativeEncoders.NativeEncodeRunning = null;
            TestFolder.Delete(dir);
        }
    });

    [Fact]
    public Task ClosingTheWindowStopsALabRun() => Headless.Run(async () =>
    {
        var w = PageShots.Open(PageNames.Lab);
        var lab = w.Page<LabPage>(PageNames.Lab);
        lab.SetFile(Tone);
        lab.SelectProfile("insane");
        var run = lab.RunAsync();
        w.Close();
        await PageShots.Until(() => run.IsCompleted, 60_000);
        Assert.False(lab.Running);
    });

    [Fact]
    public Task ClosingTheWindowDuringALabRunSaysTheRunStops() => Headless.Run(async () =>
    {
        var asked = new List<string>();
        var before = Ui.Unattended;
        Ui.Unattended = asked.Add; // answers Keep running, the default
        try
        {
            var w = PageShots.Open(PageNames.Lab);
            var lab = w.Page<LabPage>(PageNames.Lab);
            lab.SetFile(Tone);
            lab.SelectProfile("insane");
            var run = lab.RunAsync();
            Assert.Equal(["The Lab run"], w.Host.RunningOperations); // the tray's exit question names it too
            Assert.Equal(["The Lab run"], w.OperationsStoppedByClosing());
            w.Close();
            PageShots.Pump();
            Assert.Equal(["The Lab run is still running. Closing the window stops it."], asked);
            Assert.True(w.IsVisible); // kept, and the run goes on
            Assert.True(lab.Running || run.IsCompleted);

            // The self-test's close asks nothing and still stops the run.
            asked.Clear();
            w.CloseDiscarding();
            await PageShots.Until(() => run.IsCompleted, 60_000);
            Assert.Empty(asked);
            Assert.False(w.IsVisible);
            Assert.False(lab.Running);
            Assert.Empty(w.Host.RunningOperations);
        }
        finally { Ui.Unattended = before; }
    });

    [Fact]
    public void TheClosingQuestionNamesTheRunningWorkThenTheUnsavedPages()
    {
        Assert.Equal("The Lab run is still running. Closing the window stops it.\nSettings has changes that are not saved. Closing the window discards them.",
            MainWindow.CloseQuestion(["Settings"], ["The Lab run"]));
        Assert.Equal("The Lab run and The tune are still running. Closing the window stops them.", MainWindow.CloseQuestion([], ["The Lab run", "The tune"]));
        Assert.Equal(MainWindow.UnsavedQuestion(["Rules", "Settings"]), MainWindow.CloseQuestion(["Rules", "Settings"], []));
    }

    // ------------------------------------------------------------------ rules

    [Fact]
    public Task RulesFollowTheEditorAndNeverLoseIt() => Headless.Run(async () =>
    {
        var messages = new List<string>();
        var before = Ui.Unattended;
        Ui.Unattended = messages.Add;
        try
        {
            var host = new FakeHost();
            var w = PageShots.Open(PageNames.Rules, host: host.Link);
            var page = w.Page<RulesPage>(PageNames.Rules);
            await page.FirstLoad;
            Assert.False(page.HasUnsavedChanges);
            page.AddExample();
            page.AddExample();
            Assert.True(RulesPage.TryParse(page.Editor.Text!, out var rs, out _));
            Assert.Equal(["example-logs", "example-logs-2"], rs!.Rules.Select(r => r.Id));
            Assert.Equal(2, page.List.Rows.Count);
            Assert.True(page.HasUnsavedChanges);
            Assert.Equal(["Rules"], w.PagesWithUnsavedChanges());

            // Invalid JSON: Add example leaves the text alone; the list keeps the last good version and says why.
            string broken = page.Editor.Text + "{";
            page.Editor.Text = broken;
            await PageShots.Until(() => page.ParseStatus.IsVisible, 3000);
            page.AddExample();
            Assert.Equal(broken, page.Editor.Text);
            Assert.Contains(messages, m => m.Contains("does not parse", StringComparison.Ordinal));
            Assert.Equal(2, page.List.Rows.Count);

            // rules.json gains a rule elsewhere while the editor holds edits: the page says so, and Save asks first.
            page.Editor.Text = rs.ToJson();
            PageShots.Pump();
            var disk = new RuleSet();
            disk.Rules.Add(new Rule { Id = "lab-tone.wav", Actions = new RuleActions { Pipeline = "lzma" } });
            host.Rules = disk.ToJson();
            await page.CheckDiskAsync();
            Assert.True(page.ChangedNotice.IsVisible);
            messages.Clear();
            await page.SaveAsync();
            Assert.Contains(messages, m => m.Contains("lab-tone.wav", StringComparison.Ordinal));
            Assert.Equal(disk.ToJson(), host.Rules); // answered No: nothing written
            Assert.True(page.HasUnsavedChanges);

            // Null rules are refused with a reason, not an error.
            Assert.False(RulesPage.TryParse("{\"rules\":[null]}", out _, out var why));
            Assert.Contains("Rule 1", why);
            w.Close();
        }
        finally { Ui.Unattended = before; }
    });

    [Fact]
    public Task ExplainShowsTheRulesThatApply() => Headless.Run(async () =>
    {
        var w = PageShots.Open(PageNames.Rules);
        var page = w.Page<RulesPage>(PageNames.Rules);
        await page.FirstLoad;
        page.AddExample();
        page.TestPath.Text = "logs/app.log";
        await page.ExplainAsync();
        Assert.Contains("example-logs", page.TestResult.Text);
        w.Close();
    });

    // ------------------------------------------------------------------ cluster

    [Fact]
    public void ALendingPcShowsWhatItsWorkerHasDone()
    {
        Assert.Equal("This PC is a worker on port 46510.", ClusterPage.LendingText(46510, null));
        string text = ClusterPage.LendingText(46510, new Desktop.Link.WorkerFigures(2, 1, 17, 3L << 20));
        Assert.StartsWith("This PC is a worker on port 46510: 2 coordinator(s), 1 running, 17 task(s) done, ", text, StringComparison.Ordinal);
        Assert.EndsWith(" received.", text, StringComparison.Ordinal);
    }

    [Fact]
    public Task TheClusterKeyIsASecretBoxAndCopyKeepsItOutOfHistory() => Headless.Run(async () =>
    {
        var host = new FakeHost();
        var w = PageShots.Open(PageNames.Cluster, host: host.Link);
        var page = w.Page<ClusterPage>(PageNames.Cluster);
        var peer = ControlAutomationPeer.CreatePeerForElement(page.KeyBox);
        Assert.Equal(AutomationControlType.Edit, peer.GetAutomationControlType());
        Assert.Null(peer.GetProvider<Avalonia.Automation.Provider.IValueProvider>());
        Assert.False(page.KeyBox.IsUndoEnabled);

        page.GenerateKey();
        PageShots.Pump();
        Assert.True(page.HasUnsavedChanges);
        Assert.Equal(["Cluster"], w.PagesWithUnsavedChanges());
        (string Text, IReadOnlyList<string> Formats)? copied = null;
        SecretClipboard.Seam = (t, f) => copied = (t, f);
        try
        {
            w.GetVisualDescendants().OfType<Button>().Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Copy the cluster key")
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await PageShots.Until(() => copied is not null);
        }
        finally { SecretClipboard.Seam = null; }
        Assert.Equal(page.KeyBox.Text, copied!.Value.Text);
        if (OperatingSystem.IsWindows()) Assert.Equal(SecretClipboard.ExclusionFormats, copied.Value.Formats);

        await page.SaveKeyAsync();
        await PageShots.Until(() => host.Link.Settings.ClusterKeySet);
        Assert.False(page.HasUnsavedChanges);
        Assert.Equal("", page.KeyBox.Text); // the saved key is not kept in the window
        w.Close();
    });

    [Fact]
    public Task WorkersAreListedWithTheirStateInWords() => Headless.Run(async () =>
    {
        var settings = new Desktop.Settings.OsmiumSettings();
        using (var k = Core.Distributed.ClusterKey.Generate()) settings.Cluster.ClusterKey = k.ToString();
        var host = new FakeHost(settings);
        host.Workers.Add("pc-2 — 192.168.1.20:46510 — 8 slots — OK, authenticated, 16 GiB memory");
        host.Workers.Add("192.168.1.21:46510 — error: the key does not match‮");
        await PageShots.Until(() => host.Link.Settings.ClusterKeySet);
        var w = PageShots.Open(PageNames.Cluster, host: host.Link);
        var page = w.Page<ClusterPage>(PageNames.Cluster);
        await page.FindWorkersAsync();
        var rows = page.Workers.Rows.Cast<ClusterPage.WorkerRow>().ToList();
        Assert.Equal(2, rows.Count);
        Assert.True(rows[0].Ok);
        Assert.Equal("8", rows[0].Slots);
        Assert.False(rows[1].Ok);
        Assert.DoesNotContain('‮', rows[1].Status);
        PageShots.ShootClean(w, "page-cluster-workers");
        w.Close();
    });

    // ------------------------------------------------------------------ unsaved edits on close

    [Fact]
    public Task ClosingTheWindowAsksAboutSettingsRulesAndKeyEditsAndKeepsThem() => Headless.Run(async () =>
    {
        var asked = new List<string>();
        var before = Ui.Unattended;
        Ui.Unattended = asked.Add; // answers Keep editing, the default
        try
        {
            var host = new FakeHost();
            var w = PageShots.Open(PageNames.Settings, host: host.Link);
            var settings = w.Page<SettingsPage>(PageNames.Settings);
            await settings.ShowCategory("General");
            var box = (CheckBox)settings.Renderer.Rows.First(r => r.D.ValueType == typeof(bool) && r.D.WarningText is null).Editor;
            box.IsChecked = !box.IsChecked;
            w.Navigate(PageNames.Rules);
            var rules = w.Page<RulesPage>(PageNames.Rules);
            await rules.FirstLoad;
            rules.AddExample();
            w.Navigate(PageNames.Cluster);
            w.Page<ClusterPage>(PageNames.Cluster).GenerateKey();
            PageShots.Pump();

            w.Close();
            PageShots.Pump();
            var question = Assert.Single(asked);
            Assert.Contains("Settings", question);
            Assert.Contains("Rules", question);
            Assert.Contains("Cluster", question);
            Assert.True(w.IsVisible); // kept: the window and every edit
            Assert.True(settings.HasUnsavedChanges && rules.HasUnsavedChanges && w.Page<ClusterPage>(PageNames.Cluster).HasUnsavedChanges);
            Assert.Equal(0, host.Count<Desktop.Link.ApplySettings>() + host.Count<Desktop.Link.SaveRules>() + host.Count<Desktop.Link.SaveClusterKey>());

            Ui.Unattended = null; // the next close is answered Discard changes through the dialog
            MessageDialog? dialog = null;
            using (Window.WindowOpenedEvent.AddClassHandler<MessageDialog>((d, _) => dialog = d))
            {
                w.Close();
                await PageShots.Until(() => dialog is not null);
            }
            Assert.NotNull(dialog); // the question is shown, so Discard changes can be pressed
            dialog.Buttons.First(b => (string?)b.Content == "Discard changes").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await PageShots.Until(() => !w.IsVisible);
            Assert.Equal(0, host.Count<Desktop.Link.ApplySettings>() + host.Count<Desktop.Link.SaveRules>() + host.Count<Desktop.Link.SaveClusterKey>());
        }
        finally { Ui.Unattended = before; }
    });

    // ------------------------------------------------------------------ high contrast

    [Fact]
    public Task InHighContrastThePagesUseSystemColoursOnly() => Headless.Run(async () =>
    {
        var system = Enum.GetValues<Desktop.Theming.ColorToken>().Select(Theming.Tokens.HighContrastColorOf)
            .Append(Theming.Tokens.HighContrastDisabledText()).ToHashSet();
        void SystemOnly(Window w, string id)
        {
            foreach (var t in w.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.TemplatedParent is not TextBox))
                if (t.Foreground is Avalonia.Media.ISolidColorBrush b && !system.Contains(b.Color))
                    Assert.Fail($"{id}: \"{t.Text}\" is drawn in {b.Color}, not a system colour");
            foreach (var s in w.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Shape>().Where(s => s.IsEffectivelyVisible && s.TemplatedParent is null))
                if (s.Fill is Avalonia.Media.ISolidColorBrush f && f.Color.A == 255 && !system.Contains(f.Color))
                    Assert.Fail($"{id}: a {s.GetType().Name} is filled with {f.Color}, not a system colour");
            PageShots.ShootClean(w, id);
        }
        var w = PageShots.Open(PageNames.Settings, theme: "hc");
        SystemOnly(w, "settings-general");
        w.Navigate(PageNames.Rules);
        await w.Page<RulesPage>(PageNames.Rules).FirstLoad;
        w.Page<RulesPage>(PageNames.Rules).AddExample();
        SystemOnly(w, "page-rules");
        w.Navigate(PageNames.Cluster);
        SystemOnly(w, "page-cluster");
        w.Navigate(PageNames.Lab);
        SystemOnly(w, "page-lab");
        w.Close();
        var d = new TuneDialog(PageShots.Host, Tone, null, "max", startDeep: false) { RequestedThemeVariant = Render.Variant("hc") };
        Render.Show(d);
        await PageShots.Until(() => d.Analysis.IsCompleted, 30_000);
        SystemOnly(d, "dialog-tune");
        d.Close();
    });

    // ------------------------------------------------------------------ the Tune dialog

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task TheTuneDialogRendersAndFitsASmallScreen(string theme) => Headless.Run(async () =>
    {
        var d = new TuneDialog(PageShots.Host, Tone, null, "max", startDeep: false) { RequestedThemeVariant = Render.Variant(theme) };
        Render.Show(d);
        await PageShots.Until(() => d.Analysis.IsCompleted, 30_000);
        PageShots.ShootClean(d, "dialog-tune");
        // As on a 1366 × 768 screen (working area 1366 × 728): OK and Cancel stay inside the client area.
        var small = TuneDialog.SizeFor(new Size(1366, 728));
        d.Width = small.Width;
        d.Height = small.Height;
        PageShots.ShootClean(d, "dialog-tune-small");
        foreach (var b in d.Buttons)
        {
            var at = b.TranslatePoint(new Point(0, 0), d)!.Value;
            Assert.True(at.Y + b.Bounds.Height <= d.ClientSize.Height && at.X + b.Bounds.Width <= d.ClientSize.Width, $"{b.Content} is outside the client area");
        }
        d.Close();
    });

    [Fact]
    public Task TheBuilderKeepsFilterParametersAndOrder() => Headless.Run(async () =>
    {
        var d = new TuneDialog(PageShots.Host, Tone, "delta(stride=4)+transpose(stride=4)+lzma", "max", startDeep: false);
        Render.Show(d);
        await PageShots.Until(() => d.Analysis.IsCompleted, 30_000);
        string before = d.PipelineBox.Text!;
        Assert.StartsWith("delta", before);
        // A codec parameter edit rebuilds only the codec stage.
        var row = d.Parameters.Rows.First(r => r.D.ValueType == typeof(bool) || r.D.Choices is not null);
        if (row.Editor is CheckBox cb) cb.IsChecked = !cb.IsChecked;
        else if (row.Editor is ComboBox combo) combo.SelectedIndex = (combo.SelectedIndex + 1) % combo.ItemCount;
        PageShots.Pump();
        string after = d.PipelineBox.Text!;
        Assert.StartsWith(before[..before.LastIndexOf('+')], after);
        d.Close();
    });

    [Fact]
    public Task ClosingTheTuneDialogStopsItsRunAndOnlyOneRuns() => Headless.Run(async () =>
    {
        var d = new TuneDialog(PageShots.Host, Tone, "lzma", "insane", startDeep: true);
        Render.Show(d);
        d.Close(); // before the analysis is done: no deep search starts after it
        await PageShots.Until(() => d.Analysis.IsCompleted, 30_000);
        await PageShots.Until(() => d.Running.IsCompleted, 30_000);
        Assert.True(d.IsClosed);

        var d2 = new TuneDialog(PageShots.Host, Tone, "lzma", "insane", startDeep: false);
        Render.Show(d2);
        await PageShots.Until(() => d2.Analysis.IsCompleted, 30_000);
        var first = d2.DeepTuneAsync();
        Assert.Same(first, d2.QuickTestAsync()); // one run at a time
        Assert.False(d2.QuickTestButton.IsEnabled);
        d2.Close();
        await PageShots.Until(() => first.IsCompleted, 60_000);
        Assert.Null(d2.Pipeline); // closing is Cancel: nothing changes
    });
}
