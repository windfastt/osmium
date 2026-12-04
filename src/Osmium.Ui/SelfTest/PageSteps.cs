using Avalonia;
using Avalonia.Controls;
using Osmium.Desktop.Samples;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Text;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Host;
using Osmium.Ui.Pages;
using Osmium.Ui.Pages.Parts;
using Osmium.Ui.Shell;

namespace Osmium.Ui.SelfTest;

internal static partial class SelfTest
{
    /// <summary>The steps and screenshots of the Jobs, Lab, Rules, Cluster, Settings and Log pages and the Tune dialog.</summary>
    static partial void PageSteps(SelfTestContext ctx)
    {
        JobsSteps(ctx);
        LogSteps(ctx);

        string tone = ctx.SampleFiles.FirstOrDefault(f => Path.GetFileName(f) == SampleFiles.Tone) ?? "";
        if (tone.Length == 0)
        {
            try { tone = SampleFiles.Write(Path.Combine(ctx.TempDir, "page-samples")).First(f => Path.GetFileName(f) == SampleFiles.Tone); }
            catch (IOException e) { ctx.Note("sample files could not be written: " + e.Message); }
        }
        var main = ctx.HostMain();

        if (tone.Length == 0) ctx.Skip("Lab page", "no sample files");
        else
        {
            ctx.Step("Lab page after a benchmark", () =>
            {
                main.Navigate(PageNames.Lab);
                var lab = main.Page<LabPage>(PageNames.Lab);
                lab.SetFile(tone);
                lab.SelectProfile("max");
                ctx.Await(lab.RunAsync(), LabTimeout);
                if (lab.Results.Count == 0) ctx.Problem("the Lab listed no results");
                if (string.IsNullOrEmpty(lab.SmallestTile.Value)) ctx.Problem("the Smallest tile is empty");
                ctx.Shoot(main, "page-lab", "Lab page: every candidate pipeline of profile max benchmarked on tone.wav, smallest first");
            });
        }

        ctx.Step("Rules page with the example rule", () =>
        {
            main.Navigate(PageNames.Rules);
            var rules = main.Page<RulesPage>(PageNames.Rules);
            ctx.Await(rules.FirstLoad);
            rules.AddExample();
            ctx.Pump();
            ctx.Shoot(main, "page-rules", "Rules page with the example rule added, not saved yet");
        });

        ctx.Step("Cluster page with a new key", () =>
        {
            main.Navigate(PageNames.Cluster);
            var cluster = main.Page<ClusterPage>(PageNames.Cluster);
            cluster.GenerateKey();
            ctx.Pump();
            ctx.Shoot(main, "page-cluster", "Cluster page with a newly generated cluster key, shown and not saved; no workers");
        });

        ctx.Step("Cluster key copy keeps the key out of clipboard history", () =>
        {
            (string Text, IReadOnlyList<string> Formats)? copied = null;
            SecretClipboard.Seam = (t, f) => copied = (t, f);
            try
            {
                var cluster = main.Page<ClusterPage>(PageNames.Cluster);
                var copy = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(cluster).OfType<Button>()
                    .First(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Copy the cluster key");
                copy.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                ctx.WaitFor(() => copied is not null, TimeSpan.FromSeconds(10));
            }
            finally { SecretClipboard.Seam = null; }
            if (copied!.Value.Text.Length == 0) ctx.Problem("nothing was copied");
            if (OperatingSystem.IsWindows() && !SecretClipboard.ExclusionFormats.All(copied.Value.Formats.Contains))
                ctx.Problem("the copy lacks the clipboard history and cloud exclusion formats");
        });

        ctx.Step("Settings pages", () =>
        {
            main.Navigate(PageNames.Settings);
            var settings = main.Page<SettingsPage>(PageNames.Settings);
            foreach (var category in settings.CategoryNames)
            {
                ctx.Await(settings.ShowCategory(category)); // every category must render
                ctx.Pump();
                if (settings.HasUnsavedChanges) ctx.Problem($"showing {category} made an edit");
            }
            ctx.Await(settings.ShowCategory("General"));
            ctx.Shoot(main, "settings-general", "Settings: General, with the default values");
            ctx.Await(settings.ShowCategory("Experimental"));
            ctx.Shoot(main, "settings-experimental", "Settings: Experimental, with its warning");
        });

        ctx.Step("Settings: unsaved", () =>
        {
            var settings = main.Page<SettingsPage>(PageNames.Settings);
            ctx.Await(settings.ShowCategory("General"));
            var row = settings.Renderer.Rows.First(r => r.D.ValueType == typeof(bool) && r.D.WarningText is null);
            ((CheckBox)row.Editor).IsChecked = !((CheckBox)row.Editor).IsChecked;
            ctx.Pump();
            if (!settings.UnsavedBar.IsVisible) ctx.Problem("the unsaved bar is hidden after an edit");
            ctx.Shoot(main, "settings-unsaved", "Settings with an unsaved change: Revert and Apply at the bottom");
            settings.Revert();
            ctx.Pump();
            if (settings.UnsavedBar.IsVisible) ctx.Problem("the unsaved bar stays after Revert");
        });

        ctx.Step("Settings: confirmation", () =>
        {
            var settings = main.Page<SettingsPage>(PageNames.Settings);
            var asked = new List<string>();
            var before = Ui.Unattended;
            Ui.Unattended = asked.Add;
            try
            {
                var recycle = SettingReflector.Describe(new OsmiumSettings()).First(d => d.WarningText is not null && d.Label.Contains("Recycle Bin", StringComparison.Ordinal));
                ctx.Await(settings.ShowCategory(recycle.Category));
                var box = (CheckBox)settings.Renderer.Rows.Single(r => r.D.Key == recycle.Key).Editor;
                box.IsChecked = true;
                ctx.Pump();
                if (!asked.Any(a => a.StartsWith(recycle.WarningText!, StringComparison.Ordinal))) ctx.Problem("the Recycle Bin setting did not ask first");
                if (box.IsChecked == true) ctx.Problem("the Recycle Bin setting stayed on after No");
                asked.Clear();
                ctx.Await(settings.RestoreDefaultsAsync());
                if (asked.Count != 1) ctx.Problem("Restore defaults did not ask first");
                if (settings.HasUnsavedChanges) ctx.Problem("Restore defaults changed settings after No");
                foreach (var category in settings.CategoryNames)
                {
                    ctx.Await(settings.ShowCategory(category));
                    foreach (var r in settings.Renderer.Rows)
                    {
                        if (r.Editor is CheckBox { Content: not null }) ctx.Problem($"{r.D.Label}: the check box has words of its own");
                        if (r.D.ValueType.IsEnum && r.Editor is ComboBox { SelectedItem: ComboBoxItem item }
                            && (string?)item.Content != Humanize.Words(r.D.Get()!.ToString()!))
                            ctx.Problem($"{r.D.Label}: the choice is not shown in words");
                    }
                }
            }
            finally { Ui.Unattended = before; }
        });

        ctx.Step("Settings: search", () =>
        {
            var settings = main.Page<SettingsPage>(PageNames.Settings);
            ctx.Await(settings.Search("tray"));
            if (settings.Renderer.Rows.Count == 0) ctx.Problem("searching for tray found nothing");
            ctx.Shoot(main, "settings-search", "Settings: searching for tray, matches with their category");
            ctx.Await(settings.Search(""));
        });

        ctx.Step("Layout of the Settings, Lab, Rules, Cluster and Log pages", () =>
        {
            foreach (var (w, h, suffix) in new[] { (1040.0, 760.0, ""), (900.0, 600.0, "-narrow") })
            {
                main.Width = w;
                main.Height = h;
                foreach (var page in new[] { PageNames.Settings, PageNames.Lab, PageNames.Rules, PageNames.Cluster, PageNames.Log })
                {
                    main.Navigate(page);
                    ctx.Pump();
                    foreach (var finding in LayoutAudit.Run(main)) ctx.Note($"{page} at {w}×{h}: {finding}");
                    if (suffix.Length > 0) ctx.Shoot(main, $"page-{page.ToLowerInvariant()}{suffix}", $"{page} page at 900 × 600");
                }
            }
            main.Width = MainClient.Width;
            main.Height = MainClient.Height;
        });

        ctx.RestoreMain();

        if (tone.Length == 0) ctx.Skip("Tune dialog", "no sample files");
        else
            ctx.Step("Tune dialog", () =>
            {
                var d = new TuneDialog(ctx.Host, tone, null, "max", startDeep: false);
                d.Show();
                ctx.Await(d.Analysis, WorkTimeout);
                ctx.Pump();
                ctx.Shoot(d, "dialog-tune", "Tune dialog for tone.wav after its analysis, with the suggested pipeline and its parameters");
                var small = TuneDialog.SizeFor(new Size(1366, 728));
                d.Width = small.Width;
                d.Height = small.Height;
                ctx.Pump();
                foreach (var b in d.Buttons)
                    if (b.TranslatePoint(new Point(b.Bounds.Width, b.Bounds.Height), d) is not { } corner || corner.X > d.ClientSize.Width || corner.Y > d.ClientSize.Height)
                        ctx.Problem($"{b.Content} is outside the client area on a 1366 × 768 screen");
                ctx.Shoot(d, "dialog-tune-small", "Tune dialog as on a 1366 × 768 screen: OK and Cancel stay visible");
                d.Close();
            });
    }

    /// <summary>The Log page: a line this window writes comes back through the tray process's log and shows live;
    /// pause holds new lines, the level and the search narrow the list, Copy and Open log folder go through their
    /// seams. Leaves the main window on the Log page with no filter.</summary>
    private static void LogSteps(SelfTestContext ctx)
    {
        ctx.Step("Log page", () =>
        {
            var main = ctx.HostMain();
            main.Navigate(PageNames.Log);
            var log = main.Page<LogPage>(PageNames.Log);
            CheckLogPage(log,
                (level, text) => { if (level == "warn") Desktop.Link.AppLog.Warn(text); else Desktop.Link.AppLog.Info(text); },
                (what, done) =>
                {
                    try { ctx.WaitFor(done, LogWait); }
                    catch (TimeoutException) { throw new TimeoutException($"{what}: not done within {LogWait.TotalSeconds:0} s."); }
                },
                ctx.Problem,
                () => ctx.Shoot(main, "page-log", "Log page: Osmium's events as they are written, newest last"));

            string? opened = null;
            var asked = new List<string>();
            var before = Ui.Unattended;
            LogPage.OpenFolderSeam = d => opened = d;
            Ui.Unattended = asked.Add;
            try { ctx.Await(log.OpenFolderAsync()); }
            finally { LogPage.OpenFolderSeam = null; Ui.Unattended = before; }
            if (opened != AppPaths.LogDir) ctx.Problem("Open log folder did not open " + AppPaths.LogDir + (asked.Count > 0 ? ": " + asked[0] : ""));
        });
    }

    private static readonly TimeSpan LogWait = TimeSpan.FromSeconds(30);

    /// <summary>How the tray marks the lines this window forwards to its log.</summary>
    internal const string WindowLinePrefix = "window: ";

    /// <summary>
    /// The Log page's checks, shared by the self-test and its headless test: a line this window writes
    /// (<paramref name="write"/>) comes back through the tray's log, marked as the window's, and shows live; a line
    /// written while paused waits and shows on Resume; search and level narrow to the check's lines; Copy takes the
    /// line shown. <paramref name="waitFor"/> waits for a named condition and fails with that name. Leaves the page live
    /// with no filter.
    /// </summary>
    internal static void CheckLogPage(LogPage log, Action<string, string> write, Action<string, Func<bool>> waitFor, Action<string> problem, Action shoot)
    {
        string marker = "Log page check " + Guid.NewGuid().ToString("N")[..8];
        string paused = marker + " while paused";
        bool Shows(string text) => log.Shown.Any(r => r.Message == WindowLinePrefix + text);

        write("info", marker);
        waitFor("the line this window wrote shows on the Log page", () => Shows(marker));
        shoot();

        log.TogglePause();
        write("warn", paused);
        waitFor("the line written while paused is counted as waiting", () => log.Note.Contains("new line", StringComparison.Ordinal));
        if (Shows(paused)) problem("a line written while paused is shown");
        log.TogglePause();
        waitFor("Resume shows the line written while paused", () => Shows(paused));

        log.Filter(0, marker);
        if (log.Shown.Count != 2) problem($"searching for the check's lines found {log.Shown.Count}, not 2");
        log.Filter(2, marker);
        if (log.Shown.Count != 1 || log.Shown[0].Word != "Warning") problem("the Warnings level did not keep only the warning");

        string? copied = null;
        LogPage.ClipboardSeam = t => { copied = t; return Task.CompletedTask; };
        try
        {
            var copy = log.CopyAsync();
            waitFor("Copy", () => copy.IsCompleted);
        }
        finally { LogPage.ClipboardSeam = null; }
        if (copied is null || !copied.Contains("[warn] " + WindowLinePrefix + paused, StringComparison.Ordinal)) problem("Copy did not copy the line shown");
        log.Filter(0, "");
    }

    /// <summary>The Jobs page: the compression job of the Compress steps with its result and log, and the page with no
    /// jobs. Leaves the main window on the Compress page.</summary>
    private static void JobsSteps(SelfTestContext ctx)
    {
        if (ctx.JobId is not { } id) ctx.Skip("page-jobs", "the compression job did not complete");
        else
            ctx.Step("Jobs page", () =>
            {
                ctx.Main.Navigate(PageNames.Jobs);
                var page = ctx.Main.Page<JobsPage>(PageNames.Jobs);
                ctx.Await(page.SelectJob(id));
                ctx.Pump();
                var job = ctx.App.Jobs.Snapshots.First(j => j.Id == id);
                ctx.Shoot(ctx.Main, "page-jobs",
                    $"Jobs page: the sample files ({Desktop.Tray.TrayText.Bytes(job.BytesIn)}) compressed with profile max to {Desktop.Tray.TrayText.Bytes(job.BytesOut)}, with the job's planner log");
                Audit(ctx, ctx.Main, "Jobs page");
            });
        ctx.Step("Jobs page: empty", () =>
        {
            var empty = new JobsPage(ctx.Host, HostLink.Offline().Jobs);
            var w = new Window { Width = MainClient.Width, Height = MainClient.Height, Content = empty };
            w.Show();
            ctx.Pump();
            ctx.Shoot(w, "page-jobs-empty", "Jobs page with no jobs yet");
            w.Close();
        });
        ctx.RestoreMain();
    }
}
