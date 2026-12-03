using System.IO.Compression;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Osmium.Desktop.Jobs;
using Osmium.Desktop.Samples;
using Osmium.Desktop.Theming;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;
using Osmium.Ui.Pages;
using Osmium.Ui.Shell;
using Osmium.Ui.Theming;

namespace Osmium.Ui.Tests.Compress;

[Collection(nameof(CompressPageTests))]
[CollectionDefinition(nameof(CompressPageTests), DisableParallelization = true)]
public sealed class CompressPageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "osm-compress-page-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _samples;
    private readonly IReadOnlyList<string> _files;

    public CompressPageTests()
    {
        _samples = Path.Combine(_root, "samples");
        Directory.CreateDirectory(_samples);
        _files = SampleFiles.Write(_samples);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static MainWindow Open(HostLink host, string theme, double width = 1040, double height = 760, double scale = 1.0)
    {
        var w = new MainWindow(host) { Width = width, Height = height, RequestedThemeVariant = Render.Variant(theme) };
        Render.Show(w, scale);
        w.Navigate(PageNames.Compress);
        Dispatcher.UIThread.RunJobs();
        return w;
    }

    private static void AssertClean(Window w)
    {
        // The combo box's own drop-down glyph (the theme's template) is left to the kit.
        var findings = LayoutAudit.Run(w).Where(f => !f.Contains("ViewboxContainer", StringComparison.Ordinal)).ToList();
        Assert.True(findings.Count == 0, string.Join("\n", findings));
    }

    private static T Find<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("hc")]
    public Task TheFilledPageLooksLikeTheProductPage(string theme) => Headless.Run(async () =>
    {
        using var tray = new FakeTray();
        var w = Open(tray.Host, theme);
        var page = w.CompressPage;
        page.AddPaths(_files);
        Dispatcher.UIThread.RunJobs();
        Render.Shoot(w, "page-compress");
        await page.AnalyzeAsync();
        Dispatcher.UIThread.RunJobs();
        Render.Shoot(w, "page-compress-filled");
        AssertClean(w);

        var header = w.GetVisualDescendants().OfType<PageHeader>().First();
        Assert.StartsWith($"Compress · {_files.Count} items · ", header.Spec, StringComparison.Ordinal);
        Assert.EndsWith(" · Profile Balanced", header.Spec, StringComparison.Ordinal);
        Assert.Equal(CompressPage.OsaLede, header.Lede);
        var compress = Find<Button>(w, "Compress");
        Assert.Contains("primary", compress.Classes);
        Assert.True(compress.Bounds.Height >= 36 - 0.5, compress.Bounds.Height.ToString());
        // The one primary button, at the bottom right of the page.
        Assert.Single(w.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("primary") && b.IsEffectivelyVisible);
        var at = compress.TranslatePoint(new Point(compress.Bounds.Width, compress.Bounds.Height), w)!.Value;
        Assert.True(at.Y > w.Bounds.Height - 80 && at.X > w.Bounds.Width - 80, at.ToString());
        if (theme != "hc")
        {
            var frame = Render.Frame(w);
            var mid = compress.TranslatePoint(new Point(6, compress.Bounds.Height / 2), w)!.Value;
            Render.AssertToken(frame, w, mid, ColorToken.Accent, "Compress button");
            var card = Find<Card>(w, "ActionCard");
            Render.AssertToken(frame, w, card.TranslatePoint(new Point(4, card.Bounds.Height / 2), w)!.Value, ColorToken.Card, "action card");
        }
        // Rows are 30 DIPs; sizes are right-aligned; analysed files say what they are and how they will be packed.
        // (The kit's row container adds a 1-DIP focus border around the 30-DIP row.)
        Assert.All(page.List.Inner.GetRealizedContainers(), c => Assert.Contains(c.GetVisualDescendants().OfType<Grid>(), g => Math.Abs(g.Bounds.Height - 30) < 0.5));
        Assert.Contains(page.List.Rows.OfType<CompressRow>(), r => r.Detected.Length > 0 && r.DetectedDetail != null && r.Plan.StartsWith("auto", StringComparison.Ordinal));
        var names = Render.Automation(page).Select(a => a.Name).ToList();
        foreach (var n in new[] { "Format", "Save as", "Compress", "Encrypt with a password", "Files and folders to compress", "Profile: Balanced" })
            Assert.Contains(n, names);
        w.Close();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("hc")]
    public Task TheEmptyPageInvitesADrop(string theme) => Headless.Run(() =>
    {
        var w = Open(HostLink.Offline(), theme);
        Render.Shoot(w, "page-compress-empty");
        var empty = w.CompressPage.List.EmptyState!;
        Assert.True(empty.IsEffectivelyVisible);
        Assert.Equal("Nothing to compress yet", empty.ShownTitle);
        w.CompressPage.DropHighlight = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Release to add", empty.ShownTitle);
        w.CompressPage.DropHighlight = false;
        AssertClean(w);
        Assert.False(Find<Button>(w, "Compress").IsEnabled);
        w.Close();
    });

    [Theory]
    [InlineData("light", 1.0)]
    [InlineData("dark", 1.0)]
    [InlineData("light", 1.5)]
    [InlineData("light", 2.0)]
    [InlineData("hc", 1.0)]
    public Task ZipChoiceExplainsItselfAndTurnsOffWhatDoesNotApply(string theme, double scale) => Headless.Run(() =>
    {
        var w = Open(HostLink.Offline(), theme, scale: scale);
        var page = w.CompressPage;
        page.SelectFormat(zip: true);
        page.AddPaths([_samples]);
        Dispatcher.UIThread.RunJobs();
        Render.Shoot(w, "page-compress-zip");
        AssertClean(w);
        Assert.Equal(CompressPage.ZipLede, w.GetVisualDescendants().OfType<PageHeader>().First().Lede);
        Assert.Equal(CompressPage.ZipLine, Find<TextBlock>(w, "FormatLine").Text);
        Assert.False(Find<CheckBox>(w, "Encrypt").IsEnabled);
        Assert.True(Find<TextBlock>(w, "EncryptLine").IsEffectivelyVisible);
        Assert.False(Find<Button>(w, "Profile").IsEnabled);
        Assert.EndsWith(".zip", Find<TextBox>(w, "SaveAs").Text, StringComparison.Ordinal);
        Assert.All(page.List.Rows.OfType<CompressRow>(), r => Assert.StartsWith("ZIP:", r.Plan, StringComparison.Ordinal));
        // Radio semantics for screen readers.
        var segments = w.GetVisualDescendants().OfType<SegmentedChoice>().Single().Segments;
        Assert.Equal([CompressPage.OsaFormat, CompressPage.ZipFormat], segments.Select(s => AutomationProperties.GetName(s)));
        Assert.Equal(AutomationControlType.RadioButton, ControlAutomationPeer.CreatePeerForElement(segments[1]).GetAutomationControlType());
        page.SelectFormat(zip: false);
        Assert.EndsWith(".osa", Find<TextBox>(w, "SaveAs").Text, StringComparison.Ordinal);
        Assert.True(Find<CheckBox>(w, "Encrypt").IsEnabled);
        w.Close();
    });

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public Task TheNarrowPageKeepsEverythingReadable(string theme) => Headless.Run(() =>
    {
        var w = Open(HostLink.Offline(), theme, 900, 600);
        w.CompressPage.AddPaths(_files);
        Dispatcher.UIThread.RunJobs();
        Render.Shoot(w, "page-compress-narrow");
        AssertClean(w);
        w.Close();
    });

    /// <summary>Strict layout at both window sizes and both scalings, with files, ZIP and an analysis.</summary>
    [Theory]
    [InlineData(1040, 760, 1.0)]
    [InlineData(1040, 760, 2.0)]
    [InlineData(900, 600, 1.0)]
    [InlineData(900, 600, 2.0)]
    public Task TheLayoutIsCleanAtEverySizeAndScaling(double width, double height, double scale) => Headless.Run(async () =>
    {
        Assert.True(LayoutAudit.IsStrict(typeof(CompressPage)));
        var w = Open(HostLink.Offline(), "light", width, height, scale);
        w.CompressPage.AddPaths(_files);
        await w.CompressPage.AnalyzeAsync();
        Dispatcher.UIThread.RunJobs();
        AssertClean(w);
        w.CompressPage.SelectFormat(zip: true);
        Dispatcher.UIThread.RunJobs();
        AssertClean(w);
        w.Close();
    });

    [Fact]
    public Task CompressingToZipMakesAFileExplorerOpensWithEveryFileIntact() => Headless.Run(async () =>
    {
        using var tray = new FakeTray();
        var w = Open(tray.Host, "light");
        var page = w.CompressPage;
        page.SelectFormat(zip: true);
        page.AddPaths([_samples]);
        Assert.True(page.HasUnsavedChanges);
        var id = await page.StartCompressionAsync();
        Assert.NotNull(id);
        Assert.False(page.HasUnsavedChanges);
        FakeTray.Until(() => tray.Jobs.Snapshot().Any(j => j.Id == id && !j.IsActive));
        var job = tray.Jobs.Snapshot().Single(j => j.Id == id);
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(0, job.LeftOut);
        using (var zip = ZipFile.OpenRead(job.Output!))
            foreach (var e in zip.Entries.Where(e => e.Length > 0))
            {
                using var s = e.Open();
                Assert.Equal(SHA256.HashData(File.ReadAllBytes(Path.Combine([_root, .. e.FullName.Split('/')]))), SHA256.HashData(s));
            }
        Assert.Equal(PageNames.Jobs, w.CurrentPage);
        w.Close();
    });

    [Fact]
    public Task ZipWithEncryptIsRefusedBeforeAnyWork() => Headless.Run(async () =>
    {
        using var tray = new FakeTray();
        var w = Open(tray.Host, "light");
        var page = w.CompressPage;
        page.AddPaths([_samples]);
        Find<CheckBox>(w, "Encrypt").IsChecked = true;
        page.SelectFormat(zip: true);
        string? said = null;
        var before = Ui.Unattended;
        Ui.Unattended = m => said = m;
        try { Assert.Null(await page.StartCompressionAsync()); }
        finally { Ui.Unattended = before; }
        Assert.Equal(CompressPage.ZipNoEncryption, said);
        Assert.Empty(tray.Queued);
        w.Close();
    });

    [Fact]
    public Task WithEncryptByDefaultACancelledPasswordQueuesNothing() => Headless.Run(async () =>
    {
        using var tray = new FakeTray(s => s.Security.EncryptByDefault = true);
        var w = Open(tray.Host, "light");
        var page = w.CompressPage;
        Assert.True(Find<CheckBox>(w, "Encrypt").IsChecked);
        page.AddPaths([_samples]);
        Assert.Null(await page.StartCompressionAsync()); // unattended: the password prompt is cancelled
        Assert.Empty(tray.Queued);
        Assert.True(page.HasUnsavedChanges); // the list stays
        w.Close();
    });

    [Fact]
    public Task AddingSkipsPathsThatAreGoneAndKeepsATypedName() => Headless.Run(() =>
    {
        var w = Open(HostLink.Offline(), "light");
        var page = w.CompressPage;
        page.AddPaths([_files[0], Path.Combine(_root, "gone.txt")]);
        Assert.Single(page.Paths);
        var box = Find<TextBox>(w, "SaveAs");
        box.Text = Path.Combine(_root, "mine.osa");
        page.AddPaths([_files[1]]);
        Assert.Equal(Path.Combine(_root, "mine.osa"), box.Text);
        page.List.SelectAll();
        Dispatcher.UIThread.RunJobs();
        w.Close();
    });

    [Fact]
    public Task ATunedPipelineBecomesTheFilesPatchAndCancelChangesNothing() => Headless.Run(() =>
    {
        var w = Open(HostLink.Offline(), "light");
        var page = w.CompressPage;
        page.AddPaths(_files);
        page.ApplyTuned(_files[0], null);
        Assert.Empty(page.Patches);
        page.ApplyTuned(_files[0], "lzma");
        var rule = Assert.Single(page.Patches);
        Assert.Equal("lzma", rule.Actions.Pipeline);
        Assert.Equal(Path.GetFileName(_files[0]), rule.Match.Path);
        Assert.Equal("Patched: lzma", page.List.Rows.OfType<CompressRow>().First(r => r.Path == _files[0]).Plan);
        page.ApplyTuned(Path.Combine(_root, "not listed.txt"), "zstd");
        Assert.Single(page.Patches);
        w.Close();
    });

    [Fact]
    public Task TwoInputsWithTheSameNameGetTheirOwnPatches() => Headless.Run(() =>
    {
        string a = Path.Combine(_root, "a"), b = Path.Combine(_root, "b");
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        File.WriteAllText(Path.Combine(a, "readme.txt"), "a");
        File.WriteAllText(Path.Combine(b, "readme.txt"), "b");
        Assert.Equal(["readme.txt", "readme.txt (2)"], CompressPreview.RootNames([Path.Combine(a, "readme.txt"), Path.Combine(b, "readme.txt")]));
        var rule = CompressPreview.PatchRule("readme.txt (2)", isFolder: false, "exclude");
        Assert.True(rule.Matches("readme.txt (2)", 1, null));
        Assert.False(rule.Matches("readme.txt", 1, null));
    });
}
