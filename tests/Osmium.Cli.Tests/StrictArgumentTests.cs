using System.IO.Hashing;
using Osmium.Core.Container;
using Osmium.Core.Crypto;
using Osmium.Core.Pipeline;

namespace Osmium.Cli.Tests;

/// <summary>The command line never ignores what it was given: extra arguments, numbers out of range, blank --include
/// patterns and password options are refused or honoured before anything is read or written; an internal error ends
/// in one line; and lab, tune, x and cluster setup say and do what they were asked.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class StrictArgumentTests : IDisposable
{
    private readonly string _dir = TestFolder.Create("osmium-strict-");

    public StrictArgumentTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "in"));
        File.WriteAllText(Path.Combine(_dir, "in", "a.txt"), "the text file");
        File.WriteAllText(Path.Combine(_dir, "in", "b.md"), "the markdown file");
        File.WriteAllText(Path.Combine(_dir, "in", "c.bin"), "the binary file");
    }

    public void Dispose()
    {
        Cli.StandardInputOverride = null;
        Cli.BeforeCommand = null;
        TestFolder.Delete(_dir);
    }

    private string P(params string[] parts) => Path.Combine([_dir, .. parts]);

    private async Task<string> Archive(string name = "a.osa")
    {
        var r = await CliRunner.RunAsync(["a", P(name), P("in"), "--profile", "store", "-q"]);
        Assert.True(r.ExitCode == 0, r.Error);
        return P(name);
    }

    /// <summary>An archive written entry by entry, for names the archive writer of the CLI would never make.</summary>
    private string Crafted(string name, params string[] paths)
    {
        string path = P(name);
        var data = "crafted content\n"u8.ToArray();
        using var w = new OsaWriter(path);
        var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse("store", MethodRegistry.Default), data, CodecContext.None);
        int frame = w.WriteBlock(desc, BlockBody.Hash128(data), payload, data.Length);
        w.Finish([.. paths.Select(p => new ArchiveEntry
        {
            Path = p, Kind = EntryKind.File, Size = data.Length, Segments = [new Segment(frame, 0, data.Length)], Hash = XxHash128.HashToUInt128(data),
        })]);
        w.Commit(overwrite: true);
        return path;
    }

    // ------------------------------------------------------------------ arguments

    [Fact]
    public async Task TestRefusesASecondArchiveInsteadOfCheckingOnlyTheFirst()
    {
        string a = await Archive("a.osa"), b = await Archive("b.osa");
        var r = await CliRunner.RunAsync(["t", a, b]);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("osmium t takes one archive; 2 were given.", r.Error);
        Assert.DoesNotContain("OK", r.Output);
    }

    [Theory]
    [InlineData(new[] { "x", "a", "b", "c" }, "osmium x takes an archive and an optional destination; 3 were given.")]
    [InlineData(new[] { "l", "a", "b" }, "osmium l takes one archive; 2 were given.")]
    [InlineData(new[] { "info", "a", "b" }, "osmium info takes one archive; 2 were given.")]
    [InlineData(new[] { "salvage", "a", "b", "c" }, "osmium salvage takes an archive and a destination; 3 were given.")]
    [InlineData(new[] { "version", "extra" }, "osmium version takes no arguments; 1 was given.")]
    [InlineData(new[] { "rules", "check", "a.json", "b.json" }, "osmium rules takes 'check' and one rules file; 3 were given.")]
    public async Task EveryFixedArityCommandRefusesExtraArgumentsBeforeReadingAnything(string[] args, string message)
    {
        var r = await CliRunner.RunAsync(args);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains(message, r.Error);
    }

    // ------------------------------------------------------------------ numbers

    [Theory]
    [InlineData("--decode-speed", "3")]
    [InlineData("--decode-speed", "-1")]
    [InlineData("--threads", "0")]
    [InlineData("--threads", "5000")]
    [InlineData("--mem", "0")]
    [InlineData("--block", "1K")]
    [InlineData("--block", "3G")]
    public async Task ANumberOutOfRangeIsRefusedBeforeScanning(string option, string value)
    {
        // The input does not exist: a run that scanned would say so instead.
        var r = await CliRunner.RunAsync(["a", P("out.osa"), P("missing"), option, value]);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains($"{option} {value}: value out of range", r.Error);
        Assert.False(File.Exists(P("out.osa")));
    }

    // ------------------------------------------------------------------ --include

    [Fact]
    public async Task IncludeTrimsItsPatternsForExtractAndTest()
    {
        string a = await Archive();
        var x = await CliRunner.RunAsync(["x", a, P("out"), "--include", "*.txt, *.md", "-q"]);
        Assert.True(x.ExitCode == 0, x.Error);
        Assert.True(File.Exists(P("out", "in", "a.txt")));
        Assert.True(File.Exists(P("out", "in", "b.md")));
        Assert.False(File.Exists(P("out", "in", "c.bin")));

        var t = await CliRunner.RunAsync(["t", a, "--include", " *.md ,"]);
        Assert.Equal(0, t.ExitCode);
        Assert.Contains("OK — 1 file(s)", t.Output);
    }

    [Fact]
    public async Task AnIncludeOfOnlyBlanksIsRefused()
    {
        string a = await Archive();
        var r = await CliRunner.RunAsync(["x", a, P("out"), "--include", " , "]);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("--include needs at least one pattern", r.Error);
        Assert.False(Directory.Exists(P("out")));
    }

    // ------------------------------------------------------------------ passwords

    [Fact]
    public async Task BothPasswordOptionsAreRefusedBeforeTheArchiveIsRead()
    {
        var r = await CliRunner.RunAsync(["l", P("missing.osa"), "--password", "x", "--password-stdin"]);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("Give the password once", r.Error);
        Assert.DoesNotContain("missing.osa", r.Error);
    }

    [Fact]
    public async Task AnEmptyPasswordIsAPasswordWhenReading()
    {
        string path = P("enc.osa");
        var data = "secret content"u8.ToArray();
        using (var w = new OsaWriter(path, new OsaWriterOptions { Password = "the right one", Kdf = KdfParameters.Pbkdf2(100_000) }))
        {
            var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse("store", MethodRegistry.Default), data, CodecContext.None);
            int frame = w.WriteBlock(desc, BlockBody.Hash128(data), payload, data.Length);
            w.Finish([new ArchiveEntry { Path = "s.txt", Kind = EntryKind.File, Size = data.Length, Segments = [new Segment(frame, 0, data.Length)], Hash = XxHash128.HashToUInt128(data) }], ct: TestContext.Current.CancellationToken);
            w.Commit(overwrite: true);
        }
        var r = await CliRunner.RunAsync(["t", path, "--password="]);
        Assert.Equal(1, r.ExitCode);
        Assert.DoesNotContain("An empty password cannot protect", r.Error);
        Assert.Contains("password", r.Error, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ internal errors

    [Fact]
    public async Task AnInternalErrorEndsInOneLine()
    {
        Cli.BeforeCommand = () => throw new NullReferenceException("a defect");
        var r = await CliRunner.RunAsync(["methods"]);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("Osmium stopped on an internal error", r.Error);
        Assert.DoesNotContain("a defect", r.Error);
        Environment.SetEnvironmentVariable("OSMIUM_DEBUG", "1");
        try
        {
            r = await CliRunner.RunAsync(["methods"]);
            Assert.Contains("a defect", r.Error);
        }
        finally { Environment.SetEnvironmentVariable("OSMIUM_DEBUG", null); }
    }

    // ------------------------------------------------------------------ lab, x, cluster

    [Fact]
    public async Task LabSaysAnEmptyFileIsEmpty()
    {
        File.WriteAllBytes(P("empty.bin"), []);
        var r = await CliRunner.RunAsync(["lab", P("empty.bin")]);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("empty file", r.Output);
    }

    [Fact]
    public async Task ExtractCountsRefusedNamesInItsSummary()
    {
        string path = Crafted("bad.osa", "ok.txt", Path.Combine("..", "escape.txt").Replace('\\', '/'));
        var r = await CliRunner.RunAsync(["x", path, P("dest")]);
        Assert.Contains("1 refused (unsafe names)", r.Output);
        Assert.False(File.Exists(P("escape.txt")));
    }

    [Fact]
    public async Task QuietClusterSetupPrintsNothing()
    {
        var key = (await CliRunner.RunAsync(["keygen"])).Output.Trim();
        // With the details of any internal error in the output, so that a failure shows its cause.
        Environment.SetEnvironmentVariable("OSMIUM_DEBUG", "1");
        CliResult r;
        try { r = await CliRunner.RunAsync(["a", P("out.osa"), P("in"), "--profile", "store", "-q", "--workers", "auto", "--cluster-key", key]); }
        finally { Environment.SetEnvironmentVariable("OSMIUM_DEBUG", null); }
        Assert.True(r.ExitCode == 0, r.Error);
        Assert.DoesNotContain("internal error", r.Error);
        Assert.Equal("", r.Output);
    }

    [Fact]
    public void ASelectionOfEmptyFilesShowsAKnownTotal()
    {
        var text = Cli.ProgressText("Extracting", new ExtractProgress(0, 0, 1, 3, null));
        Assert.Equal("Extracting  1/3 files", text);
    }

    [Fact]
    public void ThePasswordCheckShowsItsOwnProgress()
    {
        Assert.Equal("Checking the password… 25%", Cli.ProgressText("Extracting", new ExtractProgress(0, 1000, 0, 2, null, CheckingPassword: true, CheckDone: 1, CheckTotal: 4)));
        Assert.Equal("Checking the password…", Cli.ProgressText("Extracting", new ExtractProgress(0, 1000, 0, 2, null, CheckingPassword: true)));
    }

    // ------------------------------------------------------------------ tune

    [Fact]
    public async Task TuneTakesNoRulesAndReplacesItsOwnRule()
    {
        var refused = await CliRunner.RunAsync(["tune", P("in", "a.txt"), "--rules", P("rules.json")]);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("Unknown option '--ru…' for osmium tune", refused.Error);

        string rules = P("tuned.json");
        for (int i = 0; i < 2; i++)
        {
            var r = await CliRunner.RunAsync(["tune", P("in", "a.txt"), "--profile", "fast", "--export-rule", rules]);
            Assert.True(r.ExitCode == 0, r.Error);
        }
        var set = Osmium.Core.Planning.RuleSet.Load(rules);
        Assert.Single(set.Rules, x => x.Id == "tuned-a");
    }

    [Fact]
    public async Task TuneSamplesAFileLargerThanABlock()
    {
        var rng = new Random(3);
        var big = new byte[300 << 10];
        rng.NextBytes(big);
        File.WriteAllBytes(P("big.bin"), big);
        var r = await CliRunner.RunAsync(["tune", P("big.bin"), "--profile", "fast", "--block", "128K"]);
        Assert.True(r.ExitCode == 0, r.Error);
        Assert.Contains("Sample of", r.Output);
    }
}
