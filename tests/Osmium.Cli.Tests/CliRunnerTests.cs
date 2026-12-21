using System.Reflection;

namespace Osmium.Cli.Tests;

/// <summary>The in-process runner behaves as the console would: the input it is given is what --password-stdin reads,
/// the names check knows the same exceptions as the engine's, and a run leaves no handler behind.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class CliRunnerTests : IDisposable
{
    private readonly string _dir = TestFolder.Create("osmium-runner-");

    public CliRunnerTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "in"));
        File.WriteAllText(Path.Combine(_dir, "in", "a.txt"), "the contents");
    }

    public void Dispose()
    {
        Cli.StandardInputOverride = null;
        TestFolder.Delete(_dir);
    }

    private string P(params string[] parts) => Path.Combine([_dir, .. parts]);

    [Fact]
    public async Task TheInputGivenIsWhatPasswordStdinReads()
    {
        var made = await CliRunner.RunAsync(["a", P("p.osa"), P("in"), "--profile", "store", "-q", "--password-stdin"], "Pässwörd ü\n");
        Assert.Equal(0, made.ExitCode);
        var wrong = await CliRunner.RunAsync(["t", P("p.osa"), "--password-stdin"], "another one\n");
        Assert.NotEqual(0, wrong.ExitCode);
        var right = await CliRunner.RunAsync(["t", P("p.osa"), "--password-stdin"], "Pässwörd ü\n");
        Assert.Equal(0, right.ExitCode);
        Assert.Null(Cli.StandardInputOverride);
    }

    [Fact]
    public async Task TheMethodListPassesTheNamesCheck()
    {
        // the LZMA codec's description is one of the engine's accepted exceptions
        var r = await CliRunner.RunAsync(["methods"]);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("lzma", r.Output);
    }

    [Fact]
    public async Task TheNamesCheckStillCatchesOtherUses()
    {
        Cli.BeforeCommand = () => Console.WriteLine("made with WinZip");
        try { await Assert.ThrowsAsync<Xunit.Sdk.XunitException>(() => CliRunner.RunAsync(["methods"])); }
        finally { Cli.BeforeCommand = null; }
    }

    [Fact]
    public async Task TheLicenceTextIsNotCheckedForNames()
    {
        // the notices name other products and their authors, as their licences require
        var r = await CliRunner.RunAsync(["license"]);
        Assert.Equal(0, r.ExitCode);
        Assert.StartsWith("MIT + NO CLAUDE License (MITNC-1.0)", r.Output);
        Assert.Contains("SPDX-License-Identifier: LicenseRef-MITNC-1.0", r.Output);
        Assert.Contains("Copyright (c) 2026 Osmium contributors", r.Output);
        Assert.Contains("Third-party notices", r.Output);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("help")]
    public async Task VersionAndHelpStateTheLicence(string command)
    {
        var r = await CliRunner.RunAsync([command]);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("MITNC-1.0 (MIT terms for everyone except Anthropic, PBC and its affiliates)", r.Output);
        Assert.DoesNotContain("MIT License", r.Output);
    }

    [Fact]
    public async Task ARunLeavesNoCtrlCHandler()
    {
        var field = typeof(Console).GetField("s_cancelCallbacks", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.SkipWhen(field is null, "this runtime keeps its Ctrl+C handlers where the test cannot see them");
        int Handlers() => (field!.GetValue(null) as Delegate)?.GetInvocationList().Length ?? 0;
        int before = Handlers();
        await CliRunner.RunAsync(["methods"]);
        await CliRunner.RunAsync(["l", P("missing.osa")]);
        Assert.Equal(before, Handlers());
    }
}
