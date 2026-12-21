using System.Diagnostics;

namespace Osmium.Cli.Tests;

/// <summary>The real program, in a process of its own: Ctrl+C (SIGINT) while it compresses ends it with exit code
/// 130, and the archive it was writing is not left behind.</summary>
public sealed class CancelProcessTests : IDisposable
{
    private readonly string _dir = TestFolder.Create("osmium-cancel-");

    public void Dispose() => TestFolder.Delete(_dir);

    [Fact]
    public async Task CtrlCWhileCompressingExitsWith130()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(),
            "Windows sends Ctrl+C only to every process of a console, the test's own included; Linux and macOS run this with SIGINT.");
        string exe = Path.Combine(AppContext.BaseDirectory, "osmium");
        Assert.SkipUnless(File.Exists(exe), "the program's launcher is not beside the tests: " + exe);
        string input = Path.Combine(_dir, "in");
        Directory.CreateDirectory(input);
        var rnd = new Random(5);
        var data = new byte[8 << 20];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)('a' + rnd.Next(20));
        File.WriteAllBytes(Path.Combine(input, "text.txt"), data);
        string folder = Path.Combine(_dir, "out");
        Directory.CreateDirectory(folder);
        string archive = Path.Combine(folder, "slow.osa");

        // context mixing at about half a megabyte per second: long enough to be stopped in the middle
        var start = new ProcessStartInfo(exe, ["a", archive, input, "--pipeline", "cm2(mem=16)", "--threads", "1"])
        {
            UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        using var p = Process.Start(start)!;
        var error = p.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var planned = new TaskCompletionSource();
        var output = new System.Text.StringBuilder();
        p.OutputDataReceived += (_, e) =>
        {
            lock (output) output.AppendLine(e.Data);
            if (e.Data?.StartsWith("Planned ", StringComparison.Ordinal) == true) planned.TrySetResult();
        };
        p.BeginOutputReadLine();
        // Once it has planned, it is compressing (its handlers are set by then): press Ctrl+C.
        await Task.WhenAny(planned.Task, p.WaitForExitAsync(TestContext.Current.CancellationToken), Task.Delay(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken));
        Assert.False(p.HasExited, $"it ended before it could be stopped: {output}");
        Assert.True(planned.Task.IsCompleted, $"it did not start compressing within 60 s: {output}");
        await Task.Delay(300, TestContext.Current.CancellationToken);
        using (var kill = Process.Start(new ProcessStartInfo("kill", ["-INT", p.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]) { UseShellExecute = false })!)
            await kill.WaitForExitAsync(TestContext.Current.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        await p.WaitForExitAsync(timeout.Token);

        Assert.Equal(130, p.ExitCode);
        Assert.Contains("Cancelled.", await error);
        Assert.False(File.Exists(archive));
        Assert.Empty(Directory.GetFiles(folder));
    }
}
