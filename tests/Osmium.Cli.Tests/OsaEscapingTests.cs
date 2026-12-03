using System.IO.Hashing;
using System.Text;
using Osmium.Core.Container;
using Osmium.Core.Pipeline;

namespace Osmium.Cli.Tests;

/// <summary>Text an .osa archive controls (entry paths, the profile, the plan log, error lines) reaches the terminal
/// escaped in l, info, x, t, explain and salvage; x and t select with --include as for every other format.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class OsaEscapingTests : IDisposable
{
    private const string Hostile = "a\u001b[2J\u001b]0;owned\u0007‮txt.exe";
    private readonly string _dir = TestFolder.Create("osmium-esc-");

    public OsaEscapingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        TestFolder.Delete(_dir);
    }

    private string P(params string[] parts) => Path.Combine([_dir, .. parts]);

    private string Crafted(string name, string[] paths, string? planLine = null, bool damaged = false, string profile = Hostile)
    {
        string path = P(name);
        var data = Encoding.UTF8.GetBytes("crafted content for escaping\n");
        using (var w = new OsaWriter(path))
        {
            var (desc, payload) = PipelineExecutor.Encode(PipelineSpec.Parse("store", MethodRegistry.Default), data, CodecContext.None);
            int frame = w.WriteBlock(desc, BlockBody.Hash128(data), payload, data.Length);
            var meta = new Dictionary<string, byte[]> { ["profile"] = Encoding.UTF8.GetBytes(profile) };
            if (planLine is not null) meta["plan"] = Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new[] { planLine }));
            w.Finish([.. paths.Select(p => new ArchiveEntry
            {
                Path = p, Kind = EntryKind.File, Size = data.Length, Segments = [new Segment(frame, 0, data.Length)],
                Hash = damaged ? XxHash128.HashToUInt128("other"u8) : XxHash128.HashToUInt128(data),
            })], meta);
            w.Commit(overwrite: true);
        }
        return path;
    }

    private static void AssertEscaped(CliResult r)
    {
        string all = r.Output + r.Error;
        Assert.DoesNotContain('\u001b', all);
        Assert.DoesNotContain('\u0007', all);
        Assert.DoesNotContain('‮', all);
    }

    [Fact]
    public async Task ArchiveTextIsEscapedInEveryCommand()
    {
        string archive = Crafted("hostile.osa", ["docs/" + Hostile, "plain.txt"], planLine: "group 0: " + Hostile);
        foreach (var args in new[] { new[] { "l", archive, "-v" }, ["info", archive], ["explain", archive], ["t", archive] })
        {
            var r = await CliRunner.RunAsync(args);
            AssertEscaped(r);
        }
        var l = await CliRunner.RunAsync(["l", archive]);
        Assert.Contains("\\u001b[2J", l.Output);
        Assert.Contains("<U+202E>", l.Output);
        var info = await CliRunner.RunAsync(["info", archive]);
        Assert.Contains("Profile:      a\\u001b[2J", info.Output);
        var explain = await CliRunner.RunAsync(["explain", archive]);
        Assert.Contains("group 0: a\\u001b", explain.Output);
    }

    [Fact]
    public async Task AHugePlanLogIsShownCapped()
    {
        string archive = Crafted("hugeplan.osa", ["plain.txt"], planLine: "\u200b" + new string('p', 100_000));
        var explain = await CliRunner.RunAsync(["explain", archive]);
        Assert.Equal(0, explain.ExitCode);
        string line = Assert.Single(explain.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('\r');
        Assert.StartsWith("<U+200B>ppp", line);
        Assert.Equal(Osmium.Core.Text.PlanLogText.LineMax, line.Length);
    }

    [Fact]
    public async Task AHugeProfileIsShownCapped()
    {
        string archive = Crafted("huge.osa", ["plain.txt"], profile: "\u200b" + new string('p', 100_000));
        var info = await CliRunner.RunAsync(["info", archive]);
        Assert.Equal(0, info.ExitCode);
        string line = info.Output.Split('\n').Single(l => l.StartsWith("Profile:", StringComparison.Ordinal)).TrimEnd('\r');
        Assert.StartsWith("Profile:      <U+200B>ppp", line);
        Assert.Equal(14 + Osmium.Core.Text.DisplayText.MetadataMax, line.Length);
    }

    [Fact]
    public async Task ErrorLinesOfDamagedFilesAreEscaped()
    {
        string archive = Crafted("damaged.osa", [Hostile], damaged: true);
        var t = await CliRunner.RunAsync(["t", archive]);
        Assert.Equal(2, t.ExitCode);
        AssertEscaped(t);
        var x = await CliRunner.RunAsync(["x", archive, P("out")]);
        AssertEscaped(x);
        var s = await CliRunner.RunAsync(["salvage", archive, P("salvaged")]);
        AssertEscaped(s);
    }

    [Theory]
    [InlineData("docs")]
    [InlineData("docs/")]
    public async Task IncludeOfAFolderSelectsItsSubtree(string include)
    {
        string archive = Crafted("tree.osa", ["docs/a.txt", "docs/sub/b.txt", "other.txt"]);
        var r = await CliRunner.RunAsync(["x", archive, P("out"), "--include", include, "-q"]);
        Assert.True(r.ExitCode == 0, r.Error);
        Assert.True(File.Exists(P("out", "docs", "a.txt")));
        Assert.True(File.Exists(P("out", "docs", "sub", "b.txt")));
        Assert.False(File.Exists(P("out", "other.txt")));
    }

    [Theory]
    [InlineData("x")]
    [InlineData("t")]
    public async Task AnIncludeThatMatchesNothingWarnsAndFails(string command)
    {
        string archive = Crafted("tree.osa", ["docs/a.txt"]);
        var r = await CliRunner.RunAsync(command == "x" ? ["x", archive, P("out"), "--include", "*.md"] : ["t", archive, "--include", "*.md"]);
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("--include matched no file", r.Error);
        Assert.False(Directory.Exists(P("out")));
    }

    [Fact]
    public async Task ADerivedDestinationThatIsALinkIsRefused()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("creating a symbolic link needs a privilege the Windows runners do not grant");
        string archive = Crafted("photos.osa", ["a.txt"]);
        Directory.CreateDirectory(P("elsewhere"));
        Directory.CreateSymbolicLink(P("photos"), P("elsewhere"));
        var r = await CliRunner.RunAsync(["x", archive]);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("is a link", r.Error);
        Assert.Empty(Directory.GetFileSystemEntries(P("elsewhere")));
    }
}
