using Osmium.Core.Codecs.Native;

namespace Osmium.Cli.Tests;

/// <summary>--encoders auto|native|managed chooses the encoders for the commands that compress, before anything uses
/// them; an unknown value is refused with the values it takes, and commands that do not compress do not take it.
/// The process's own choice is never touched: the configure step is replaced.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class EncoderOptionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "osmium-enc-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<(EncoderMode Mode, string? Reason)> _configured = [];
    private readonly Action<EncoderMode, string?> _real = Cli.ConfigureEncoders;

    public EncoderOptionTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "in"));
        File.WriteAllText(Path.Combine(_dir, "in", "a.txt"), "the contents");
        Cli.ConfigureEncoders = (m, r) => _configured.Add((m, r));
    }

    public void Dispose()
    {
        Cli.ConfigureEncoders = _real;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string P(params string[] parts) => Path.Combine([_dir, .. parts]);

    [Theory]
    [InlineData("managed", EncoderMode.Managed)]
    [InlineData("Native", EncoderMode.Native)]
    [InlineData("auto", EncoderMode.Auto)]
    public async Task TheModeIsChosenBeforeCompressing(string value, EncoderMode mode)
    {
        var r = await CliRunner.RunAsync(["a", P("out.osa"), P("in"), "--profile", "store", "--encoders", value, "-q"]);
        Assert.Equal(0, r.ExitCode);
        Assert.Single(_configured);
        Assert.Equal(mode, _configured[0].Mode);
        if (mode == EncoderMode.Managed) Assert.Contains("--encoders managed", _configured[0].Reason);
    }

    [Fact]
    public async Task AnUnknownValueIsRefusedBeforeAnythingIsWritten()
    {
        var r = await CliRunner.RunAsync(["a", P("out.osa"), P("in"), "--encoders", "fast"]);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("--encoders must be auto, native or managed (got fast)", r.Error);
        Assert.Empty(_configured);
        Assert.False(File.Exists(P("out.osa")));
    }

    [Fact]
    public async Task ACommandThatDoesNotCompressRefusesIt()
    {
        var r = await CliRunner.RunAsync(["l", P("none.osa"), "--encoders", "managed"]);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("Unknown option '--en…' for osmium l", r.Error);
        Assert.Empty(_configured);
    }

    [Fact]
    public async Task VersionNamesTheEncoders()
    {
        var r = await CliRunner.RunAsync(["version"]);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("Encoders: ", r.Output);
    }
}
