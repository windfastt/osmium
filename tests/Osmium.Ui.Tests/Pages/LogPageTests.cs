using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Osmium.Desktop.Link;
using LogPage = Osmium.Ui.Pages.LogPage;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Host;
using Osmium.Ui.Pages;
using Osmium.Ui.Shell;

namespace Osmium.Ui.Tests.Pages;

/// <summary>The Log page: the tray's lines followed live, pause, level and search, copy and save, escaped text, and a
/// bounded list that keeps showing new lines however long the session.</summary>
[Collection(nameof(Shell.ShellTests))]
public class LogPageTests
{
    public static TheoryData<string> Themes => new() { "light", "dark" };

    [Fact]
    public void TheNameSuggestedForSavingUsesTheGregorianCalendarUnderEveryRegionalSetting()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // Arabic (Saudi Arabia) dates by the Umm al-Qura calendar: 2026 is 1448 there.
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ar-SA");
            Assert.Equal("osmium-log-20261203-094100.txt", LogPage.SuggestedName(Start));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    private static readonly DateTime Start = new(2026, 12, 3, 9, 41, 0, DateTimeKind.Local);

    private static LogEntry E(int i, string level = "info", string? message = null) =>
        new(Start.AddMilliseconds(i * 250), level, message ?? $"line {i}");

    private static LogEntry[] Sample() =>
    [
        new(Start, "info", "Osmium started; the window process connected in 182 ms"),
        new(Start.AddSeconds(2), "info", "Compress: holiday-photos.osa, 1,204 files, profile max"),
        new(Start.AddSeconds(9), "warn", "Worker LAB-PC did not answer within 5 s; its blocks run here"),
        new(Start.AddSeconds(14), "info", "Compress: holiday-photos.osa finished, 2.31 GiB to 1.87 GiB, verified"),
        new(Start.AddSeconds(20), "error", "Extract: report.osa failed: block 12 does not match its checksum"),
        new(Start.AddSeconds(21), "info", "Explorer command: Extract here, 3 archives"),
    ];

    private static (MainWindow Window, LogPage Page, FakeHost Host) Open(string theme = "light", double width = 1040, double height = 760)
    {
        var host = new FakeHost();
        var w = PageShots.Open(PageNames.Log, width, height, theme, host: host.Link);
        return (w, w.Page<LogPage>(PageNames.Log), host);
    }

    // ------------------------------------------------------------------ renders

    [Theory]
    [MemberData(nameof(Themes))]
    public Task ThePageRendersCleanAtBothSizes(string theme) => Headless.Run(async () =>
    {
        foreach (var (width, height, suffix) in PageShots.Sizes)
        {
            var (w, page, host) = Open(theme, width, height);
            PageShots.ShootClean(w, "page-log-empty" + suffix);
            Assert.Equal("Nothing logged yet", page.List.EmptyState!.ShownTitle);
            host.Log(Sample());
            await PageShots.Until(() => page.Shown.Count == 6);
            Assert.Equal("LOG · 6 EVENTS · 1 ERROR · 1 WARNING", page.Spec);
            PageShots.ShootClean(w, "page-log" + suffix);
            w.Close();
        }
    });

    [Fact]
    public Task InHighContrastThePageUsesSystemColoursOnly() => Headless.Run(async () =>
    {
        var system = Enum.GetValues<Desktop.Theming.ColorToken>().Select(Theming.Tokens.HighContrastColorOf)
            .Append(Theming.Tokens.HighContrastDisabledText()).ToHashSet();
        var (w, page, host) = Open("hc");
        host.Log(Sample());
        await PageShots.Until(() => page.Shown.Count == 6);
        PageShots.Pump();
        foreach (var t in w.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.TemplatedParent is not TextBox))
            if (t.Foreground is Avalonia.Media.ISolidColorBrush b && !system.Contains(b.Color))
                Assert.Fail($"\"{t.Text}\" is drawn in {b.Color}, not a system colour");
        foreach (var d in w.GetVisualDescendants().OfType<Border>().Where(d => d.IsEffectivelyVisible && d.Width == 8 && d.Height == 8))
            if (d.Background is Avalonia.Media.ISolidColorBrush f && !system.Contains(f.Color))
                Assert.Fail($"a level dot is filled with {f.Color}, not a system colour");
        PageShots.ShootClean(w, "page-log-hc");
        w.Close();
    });

    [Fact]
    public Task EveryControlHasANameAndEveryLevelAWord() => Headless.Run(async () =>
    {
        var (w, page, host) = Open();
        host.Log(Sample());
        await PageShots.Until(() => page.Shown.Count == 6);
        PageShots.Pump();
        foreach (var c in w.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c is Button or TextBox or ListBox && c.FindAncestorOfType<LogPage>() is not null))
            Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(c)), $"{c.GetType().Name} \"{(c as ContentControl)?.Content}\" has no name");
        var names = w.GetVisualDescendants().OfType<StackPanel>().Select(AutomationProperties.GetName).ToHashSet();
        Assert.Contains("Error", names);
        Assert.Contains("Warning", names);
        Assert.Contains("Info", names);
        Assert.Equal("Log lines", page.List.ListName);
        w.Close();
    });

    // ------------------------------------------------------------------ live tail

    [Fact]
    public Task NewLinesAppearLiveAndPauseHoldsThemUntilResume() => Headless.Run(async () =>
    {
        var (w, page, host) = Open();
        host.Log(E(0), E(1));
        await PageShots.Until(() => page.Shown.Count == 2);
        page.List.SelectedItem = page.Shown[0];

        page.TogglePause();
        Assert.True(page.Paused);
        Assert.Equal("Resume", page.PauseButton.Content);
        host.Log(E(2), E(3), E(4));
        await PageShots.Until(() => page.Kept == 5);
        PageShots.Pump();
        Assert.Equal(2, page.Shown.Count);
        Assert.Contains("3 new lines wait", page.Note);

        page.TogglePause();
        PageShots.Pump();
        Assert.False(page.Paused);
        Assert.Equal(["line 0", "line 1", "line 2", "line 3", "line 4"], page.Shown.Select(r => r.Message));
        Assert.Same(page.Shown[0], page.List.SelectedItem); // the selection stays
        Assert.DoesNotContain("Paused", page.Note);
        w.Close();
    });

    [Fact]
    public Task PastTheLimitThePageKeepsTheNewestLinesAndSaysSo() => Headless.Run(async () =>
    {
        var (w, page, host) = Open();
        // Five times the tray's own memory: the newest line must still show.
        int total = LogPage.Capacity * 5 + 123;
        for (int i = 0; i < total; i += 500)
            host.Log(Enumerable.Range(i, Math.Min(500, total - i)).Select(n => E(n)).ToArray());
        await PageShots.Until(() => page.Shown.Count > 0 && page.Shown[^1].Message == $"line {total - 1}", 20_000);
        Assert.Equal(LogPage.Capacity, page.Kept);
        Assert.Equal(LogPage.Capacity, page.Shown.Count);
        Assert.Equal(total - LogPage.Capacity, page.Dropped);
        Assert.Equal($"line {total - LogPage.Capacity}", page.Shown[0].Message);
        Assert.Contains("Showing the last 2,000 lines", page.Note);
        w.Close();
    });

    [Fact]
    public Task WhileThePageIsPausedLinesPastTheWindowsOwnLimitAreCountedNotTakenForANewConnection() => Headless.Run(async () =>
    {
        var (w, page, host) = Open();
        host.Log(E(0), E(1), E(2));
        await PageShots.Until(() => page.Kept == 3);
        page.TogglePause();
        // More lines than the window keeps, in small bursts: once it drops its oldest, every burst shifts the list.
        int more = HostLink.LogKept + 700;
        for (int i = 0; i < more; i += 100)
            host.Log(Enumerable.Range(3 + i, Math.Min(100, more - i)).Select(n => E(n)).ToArray());
        await PageShots.Until(() => page.Note.Contains($"{more:N0} new lines wait", StringComparison.Ordinal), 20_000);
        PageShots.Pump();
        Assert.Equal(["line 0", "line 1", "line 2"], page.Shown.Select(r => r.Message));
        Assert.Equal(3 + more - LogPage.Capacity, page.Dropped);
        page.TogglePause();
        PageShots.Pump();
        Assert.Equal($"line {3 + more - 1}", page.Shown[^1].Message);
        Assert.Equal(LogPage.Capacity, page.Shown.Count);
        w.Close();
    });

    [Fact]
    public Task TheSelfTestsChecksPassWhenTheTrayMarksTheWindowsLines() => Headless.Run(() =>
    {
        var (w, page, host) = Open();
        var problems = new List<string>();
        bool shot = false;
        SelfTest.SelfTest.CheckLogPage(page,
            (level, text) => _ = host.Link.SendWindowLogAsync([new LogEntry(DateTime.Now, level, text)]),
            (what, done) =>
            {
                var until = DateTime.UtcNow.AddSeconds(10);
                while (!done())
                {
                    if (DateTime.UtcNow > until) Assert.Fail(what + ": not done within 10 s");
                    PageShots.Pump();
                    Thread.Sleep(10);
                }
            },
            problems.Add,
            () => shot = true);
        Assert.Empty(problems);
        Assert.True(shot);
        Assert.False(page.Paused);
        w.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task ANewConnectionStartsTheListAgain() => Headless.Run(async () =>
    {
        var (w, page, host) = Open();
        host.Log(E(0), E(1), E(2));
        await PageShots.Until(() => page.Shown.Count == 3);
        host.LogFromStart(E(7, message: "after the restart"), E(8));
        await PageShots.Until(() => page.Shown.Count == 2);
        Assert.Equal("after the restart", page.Shown[0].Message);
        host.Log(E(9));
        await PageShots.Until(() => page.Shown.Count == 3);
        // A tray process that starts with nothing logged yet.
        host.LogFromStart();
        await PageShots.Until(() => page.Shown.Count == 0);
        host.Log(E(10));
        await PageShots.Until(() => page.Shown.Count == 1);
        Assert.Equal("line 10", page.Shown[0].Message);
        w.Close();
    });

    // ------------------------------------------------------------------ level and search

    [Fact]
    public Task LevelAndSearchNarrowTheLines() => Headless.Run(async () =>
    {
        var (w, page, host) = Open();
        host.Log(Sample());
        await PageShots.Until(() => page.Shown.Count == 6);

        page.Filter(1, "");
        Assert.Equal(["Error"], page.Shown.Select(r => r.Word));
        Assert.Contains("1 of 6 lines match", page.Note);
        page.Filter(2, "");
        Assert.Equal(["Warning"], page.Shown.Select(r => r.Word));
        page.Filter(3, "");
        Assert.Equal(4, page.Shown.Count);
        page.Filter(0, "HOLIDAY");
        Assert.Equal(2, page.Shown.Count);
        page.Filter(1, "holiday");
        Assert.Empty(page.Shown);
        Assert.Equal("No lines match", page.List.EmptyState!.ShownTitle);
        PageShots.ShootClean(w, "page-log-no-match");

        // New lines that match appear while a filter is on.
        host.Log(new LogEntry(Start.AddMinutes(1), "error", "Holiday archive could not be read"));
        await PageShots.Until(() => page.Shown.Count == 1);
        page.Filter(0, "");
        Assert.Equal(7, page.Shown.Count);
        Assert.DoesNotContain("match", page.Note);
        w.Close();
    });

    // ------------------------------------------------------------------ escaping, copy, save, folder

    [Fact]
    public Task HostileTextIsShownEscapedAndCopiedEscaped() => Headless.Run(async () =>
    {
        var (w, page, host) = Open();
        host.Log(new LogEntry(Start, "warn", "name‮gpj.exe\nsecond line\u001b[31m"), new LogEntry(Start.AddSeconds(1), "trace\u0007", "odd level"));
        await PageShots.Until(() => page.Shown.Count == 2);
        PageShots.Pump();
        Assert.Equal("name<U+202E>gpj.exe\\u000asecond line\\u001b[31m", page.Shown[0].Message);
        Assert.Equal("trace\\u0007", page.Shown[1].Word);
        foreach (var t in w.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text is not null))
            Assert.DoesNotContain(t.Text!, c => c < ' ' || c == '‮' || c == '\u0007');

        string? copied = null;
        LogPage.ClipboardSeam = t => { copied = t; return Task.CompletedTask; };
        try { await page.CopyAsync(); }
        finally { LogPage.ClipboardSeam = null; }
        Assert.Equal("09:41:00.000 [warn] name<U+202E>gpj.exe\\u000asecond line\\u001b[31m" + Environment.NewLine
            + "09:41:01.000 [trace\\u0007] odd level" + Environment.NewLine, copied);
        w.Close();
    });

    [Fact]
    public Task CopyTakesTheSelectedLinesOrElseEveryLineShown() => Headless.Run(async () =>
    {
        var (w, page, host) = Open();
        host.Log(Sample());
        await PageShots.Until(() => page.Shown.Count == 6);
        page.Filter(3, "");
        Assert.Equal(4, page.TextOf(selection: true).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
        page.List.SelectedItem = page.Shown[1];
        PageShots.Pump();
        Assert.Equal(page.Shown[1].Line + Environment.NewLine, page.TextOf(selection: true));
        Assert.Equal(4, page.TextOf(selection: false).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
        w.Close();
    });

    [Fact]
    public Task SaveAsWritesTheLinesShownAndLeavesNoTemporaryFile() => Headless.Run(async () =>
    {
        string dir = Path.Combine(Path.GetTempPath(), "osmium-log-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var (w, page, host) = Open();
            host.Log(Sample());
            await PageShots.Until(() => page.Shown.Count == 6);
            string path = Path.Combine(dir, "log.txt");
            File.WriteAllText(path, "older text that is replaced");
            await page.SaveAsync(path);
            Assert.Equal(page.TextOf(selection: false), File.ReadAllText(path));
            Assert.Equal([Path.GetFullPath(path)], Directory.GetFiles(dir).Select(Path.GetFullPath));

            // A save that fails says so and leaves nothing behind.
            var messages = new List<string>();
            var before = Ui.Unattended;
            Ui.Unattended = messages.Add;
            try { await page.SaveAsync(Path.Combine(dir, "missing", "log.txt")); }
            finally { Ui.Unattended = before; }
            Assert.Single(messages);
            Assert.StartsWith("The log could not be saved", messages[0]);
            Assert.Single(Directory.GetFileSystemEntries(dir));
            w.Close();
        }
        finally { Directory.Delete(dir, recursive: true); }
    });

    [Fact]
    public Task OpenLogFolderOpensTheTrayLogFolder() => Headless.Run(async () =>
    {
        var (w, page, _) = Open();
        string? opened = null;
        var messages = new List<string>();
        var before = Ui.Unattended;
        LogPage.OpenFolderSeam = d => opened = d;
        Ui.Unattended = messages.Add;
        try { await page.OpenFolderAsync(); }
        finally { LogPage.OpenFolderSeam = null; Ui.Unattended = before; }
        if (Directory.Exists(Desktop.Settings.AppPaths.LogDir)) Assert.Equal(Desktop.Settings.AppPaths.LogDir, opened);
        else Assert.StartsWith("Nothing has been written to the log folder yet", Assert.Single(messages));
        w.Close();
    });
}
