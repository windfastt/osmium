using System.IO.Pipes;
using Osmium.Desktop.Ipc;

namespace Osmium.Desktop.Tests;

/// <summary>The pipe between Explorer's short-lived instances and the running one stays up whatever a client does.</summary>
public class IpcHardeningTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string NewName() => IpcProtocol.PipeName("hard-" + Guid.NewGuid().ToString("N")[..8], 1);
    private static readonly string Abs = Path.GetFullPath(Path.Combine("x", "a.txt"));

    [Theory]
    [InlineData("invoke", "a\0b")]
    [InlineData("invoke", "")]
    [InlineData("invoke", "relative.txt")]
    [InlineData("format", null)]
    public void MessagesAForwarderNeverSendsAreRefused(string type, string? arg)
    {
        var m = new IpcMessage { Type = type, Args = arg is null ? [] : [arg] };
        Assert.Throws<InvalidDataException>(() => IpcProtocol.Validate(m));
        Assert.Throws<InvalidDataException>(() => IpcProtocol.Validate(new IpcMessage { Args = Enumerable.Repeat(Abs, IpcProtocol.MaxArgs + 1).ToArray() }));
        Assert.Throws<InvalidDataException>(() => IpcProtocol.Validate(new IpcMessage { Verb = "open\0", Args = [Abs] }));
        IpcProtocol.Validate(new IpcMessage { Verb = "open", Args = [Abs] });
    }

    [Fact]
    public async Task AClientThatNeverSendsIsDroppedAtItsDeadlineAndOthersAreServed()
    {
        var before = IpcServer.ReadDeadline;
        IpcServer.ReadDeadline = TimeSpan.FromMilliseconds(300);
        try
        {
            string name = NewName();
            int got = 0;
            await using var server = new IpcServer(name, _ => { Interlocked.Increment(ref got); return Task.CompletedTask; });
            server.Start();
            // More silent clients than the server handles at once: they hold every slot until their deadline.
            var silent = new List<NamedPipeClientStream>();
            for (int i = 0; i < IpcServer.MaxConcurrent + 2; i++)
            {
                var c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await c.ConnectAsync(500, Ct); silent.Add(c); } catch (TimeoutException) { c.Dispose(); }
            }
            // Once their deadline passed the server takes others again (on Linux a client queued behind a dropped one may
            // see the drop, so a forward is tried until it is answered).
            bool served = false;
            for (int i = 0; i < 20 && !served; i++)
                served = await IpcProtocol.ForwardAsync(name, new IpcMessage { Verb = "open", Args = [Abs] }, TimeSpan.FromSeconds(5), Ct);
            Assert.True(served);
            Assert.Equal(1, got);
            foreach (var c in silent) await c.DisposeAsync();
        }
        finally { IpcServer.ReadDeadline = before; }
    }

    [Fact]
    public async Task TheServerSurvivesAPipeThatCannotBeCreated()
    {
        string name = NewName();
        int fails = 2, created = 0;
        var problems = new List<string>();
        await using var server = new IpcServer(name, _ => Task.CompletedTask, (n, first) =>
        {
            Interlocked.Increment(ref created);
            if (Interlocked.Decrement(ref fails) >= 0) throw new IOException("the name is taken");
            return new NamedPipeServerStream(n, PipeDirection.InOut, IpcServer.MaxConcurrent + 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        });
        server.Problem += problems.Add;
        server.Start();
        Assert.True(await IpcProtocol.ForwardAsync(name, new IpcMessage { Type = "ping" }, TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(["the name is taken", "the name is taken"], problems);
        Assert.True(created >= 3);
    }

    [Fact]
    public async Task TheForwarderLearnsTheRunningInstancesProcessFirst()
    {
        string name = NewName();
        await using var server = new IpcServer(name, _ => Task.CompletedTask);
        server.Start();
        int? pid = null;
        Assert.True(await IpcProtocol.ForwardAsync(name, new IpcMessage { Type = "show" }, TimeSpan.FromSeconds(10), Ct, connected: p => pid = p));
        Assert.Equal(OperatingSystem.IsWindows() ? Environment.ProcessId : 0, pid);
    }
}

/// <summary>Explorer is started by its full path with arguments that name exactly one whole path.</summary>
public class ExplorerArgumentsTests
{
    [Fact]
    public void AFileIsSelectedAndAFolderOpenedAndAnythingOddIsRefused()
    {
        string file = Path.GetFullPath(Path.Combine("a b", "c.osa"));
        Assert.Equal($"/select,\"{file}\"", Osmium.Desktop.Link.ProgramFiles.ExplorerArguments(file, isFile: true));
        Assert.Equal($"\"{file}\"", Osmium.Desktop.Link.ProgramFiles.ExplorerArguments(file, isFile: false));
        Assert.Null(Osmium.Desktop.Link.ProgramFiles.ExplorerArguments("relative", isFile: false));
        Assert.Null(Osmium.Desktop.Link.ProgramFiles.ExplorerArguments(file + "\" x", isFile: true));
        Assert.Null(Osmium.Desktop.Link.ProgramFiles.ExplorerArguments(file + "\n", isFile: true));
    }
}
