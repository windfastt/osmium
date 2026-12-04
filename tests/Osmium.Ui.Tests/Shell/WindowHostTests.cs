using Avalonia.Threading;
using Osmium.Desktop.Link;
using Osmium.Ui.Host;

namespace Osmium.Ui.Tests.Shell;

/// <summary>The window process's side of the link: its arguments, the linger's two-phase exit, the log forwarded to the
/// tray, and what happens when the tray process stops and comes back.</summary>
[Collection(nameof(ShellTests))]
public class WindowHostTests
{
    /// <summary>A tray end for tests: answers "may I exit?" as told and keeps the window's log lines.</summary>
    private sealed class FakeTray
    {
        private readonly ILinkTransport _t;
        public bool MayExit { get; set; }
        public List<LinkMessage> Received { get; } = [];

        public FakeTray(ILinkTransport t)
        {
            _t = t;
            _ = Task.Run(async () =>
            {
                while (await _t.ReceiveAsync() is { } m)
                {
                    lock (Received) Received.Add(m);
                    if (m is MayExitRequest) await _t.SendAsync(new MayExitReply(MayExit) { Id = 9000 + m.Id, ReplyTo = m.Id });
                }
            });
        }

        public int Count<T>() { lock (Received) return Received.OfType<T>().Count(); }
        public IEnumerable<T> All<T>() { lock (Received) return Received.OfType<T>().ToList(); }
        public ValueTask StopAsync() => _t.DisposeAsync();
    }

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 200 && !done(); i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
        Assert.True(done());
    }

    /// <summary>A link whose tray end has gone: every send fails as a broken or closed pipe does.</summary>
    private sealed class BrokenLink(Exception failure) : ILinkTransport
    {
        public Task SendAsync(LinkMessage message, CancellationToken ct = default) => Task.FromException(failure);
        public async Task<LinkMessage?> ReceiveAsync(CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return null; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("io")]
    [InlineData("disposed")]
    public async Task AboutShowsThisProcesssFingerprintWhenTheTrayGoesWhileAsked(string how)
    {
        Exception failure = how == "io" ? new IOException("Pipe is broken.") : new ObjectDisposedException("pipe");
        var host = HostLink.Connect(new BrokenLink(failure));
        Assert.Equal(Desktop.AboutInfo.EngineFingerprint(), await host.EngineFingerprintAsync());
    }

    [Fact]
    public void TheWindowTakesTheLinksNameAndNothingElse()
    {
        Assert.Equal(new WindowArgs("Osmium.App.S-1-5-21-1.1.link", false, false, null), WindowArgs.Parse(["--link", "Osmium.App.S-1-5-21-1.1.link"]));
        Assert.True(WindowArgs.Parse(["--link", "x.link", "--selftest-window"]).SelfTest);
        Assert.Null(WindowArgs.Parse(["--link", @"..\..\pipe\evil"]).Link);
        Assert.Null(WindowArgs.Parse([]).Link);
        Assert.Equal(new WindowArgs(null, false, true, "out.log"), WindowArgs.Parse(["--smoke-alone", "out.log"]));
        Assert.Equal(new WindowArgs(null, false, true, null), WindowArgs.Parse(["--smoke-alone"]));
        var run = WindowArgs.Parse(["--link", "x.link", "--selftest-window", "--selftest-out", "out", "--selftest-dark"]);
        Assert.Equal(("out", true), (run.SelfTestOut, run.SelfTestDark));
        // Without the self-test switch, the run's folder and theme are not taken.
        var plain = WindowArgs.Parse(["--link", "x.link", "--selftest-out", "out", "--selftest-dark"]);
        Assert.Equal((null, false), (plain.SelfTestOut, plain.SelfTestDark));
        Assert.Equal("shell", WindowArgs.Parse(["--selftest-window", "--selftest-out", "o", "--selftest-probe", "shell"]).SelfTestProbe);
        Assert.Null(WindowArgs.Parse(["--selftest-probe", "shell"]).SelfTestProbe);
    }

    [Fact]
    public void AWindowKeptBehindIsAnnouncedWithWhatIsWaiting()
    {
        Assert.Equal("Osmium is waiting for you: Password for photos.osa. Its taskbar button is flashing.",
            Foreground.Announcement("Password for photos.osa"));
        Assert.Equal("Osmium is waiting for you. Its taskbar button is flashing.", Foreground.Announcement("Osmium"));
        Assert.Equal("Osmium is waiting for you. Its taskbar button is flashing.", Foreground.Announcement(null));
    }

    [Fact]
    public Task TheClipboardIsKeptOnExitAlsoAfterTheWindowClosed() => Headless.Run(async () =>
    {
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        var fake = new FakeTray(tray);
        var host = HostLink.Connect(window);
        var main = host.EnsureMain();
        main.Show();
        Dispatcher.UIThread.RunJobs();
        main.Close();
        Dispatcher.UIThread.RunJobs();
        await host.FlushClipboardAsync(); // no window: the thread's clipboard is flushed instead, without throwing
        await fake.StopAsync();
    });

    [Fact]
    public Task TheLingerAsksFirstAndExitsOnlyOnYes() => Headless.Run(async () =>
    {
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        var fake = new FakeTray(tray);
        var now = DateTime.UtcNow;
        var host = HostLink.Connect(window);
        int? exited = null;
        var life = new WindowHost(host, null, code => exited = code, new LingerClock(LinkProtocol.Linger, () => now));

        var main = host.EnsureMain();
        main.Show();
        Dispatcher.UIThread.RunJobs();
        now += TimeSpan.FromMinutes(10);
        await life.OnTickAsync();
        Assert.Equal(0, fake.Count<MayExitRequest>()); // a window is open
        main.Close();
        Dispatcher.UIThread.RunJobs();
        now += TimeSpan.FromMinutes(2);
        await life.OnTickAsync();
        Assert.Equal(0, fake.Count<MayExitRequest>()); // not yet: 3 minutes

        now += TimeSpan.FromMinutes(1.5);
        await life.OnTickAsync(); // the tray says no: something is in flight
        Assert.Equal(1, fake.Count<MayExitRequest>());
        Assert.Null(exited);
        await life.OnTickAsync();
        Assert.Equal(1, fake.Count<MayExitRequest>()); // the linger started again

        fake.MayExit = true;
        now += TimeSpan.FromMinutes(3);
        await life.OnTickAsync();
        Assert.Equal(0, exited);
    });

    [Fact]
    public Task TheWindowsLogLinesGoToTheTraysLog() => Headless.Run(async () =>
    {
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        var fake = new FakeTray(tray);
        var host = HostLink.Connect(window);
        var life = new WindowHost(host, null, _ => { });
        life.Start();
        try
        {
            int before = life.Unsent; // what this process logged before Start (its start lines) is sent too
            AppLog.Info("from the window");
            Assert.Equal(before + 1, life.Unsent);
            life.FlushLog();
            await Until(() => fake.All<WindowLog>().SelectMany(l => l.Entries).Any(e => e.Message == "from the window"));
            Assert.Equal(0, life.Unsent);
        }
        finally { AppLog.Sink = null; }
    });

    [Fact]
    public Task WithoutAWindowTheProcessEndsWhenTheTrayStops() => Headless.Run(async () =>
    {
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        var fake = new FakeTray(tray);
        var host = HostLink.Connect(window);
        int? exited = null;
        _ = new WindowHost(host, null, code => exited = code);
        await fake.StopAsync();
        await Until(() => exited is not null);
        Assert.Equal(0, exited);
    });

    [Fact]
    public Task AnOpenWindowKeepsItsEditsAndLinksAgainWhenATrayAnswers() => Headless.Run(async () =>
    {
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        var fake = new FakeTray(tray);
        var host = HostLink.Connect(window);
        var (tray2, window2) = InMemoryLinkTransport.CreatePair();
        var fake2 = new FakeTray(tray2);
        int? exited = null;
        var life = new WindowHost(host, () => Task.FromResult(new LinkConnection(LinkOutcome.Connected, window2, LinkMode.Normal, null, null)),
            code => exited = code);
        var main = host.EnsureMain();
        main.Show();
        Dispatcher.UIThread.RunJobs();

        await fake.StopAsync();
        await Until(() => host.Disconnected);
        Assert.Null(exited);
        Assert.True(main.DisconnectedBanner.IsVisible);

        await life.OnTickAsync();
        Assert.True(host.Connected);
        Assert.False(main.DisconnectedBanner.IsVisible);
        host.Notify(NotifyKind.Info, "t", "b", null);
        await Until(() => fake2.Count<NotifyRequest>() == 1);
        main.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.Null(exited); // linked again: closing the window starts the linger, it does not end the process
    });

    [Fact]
    public Task ClosingTheWindowWhileTheTrayIsGoneEndsTheProcess() => Headless.Run(async () =>
    {
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        var fake = new FakeTray(tray);
        var host = HostLink.Connect(window);
        int? exited = null;
        _ = new WindowHost(host, null, code => exited = code);
        var main = host.EnsureMain();
        main.Show();
        Dispatcher.UIThread.RunJobs();
        await fake.StopAsync();
        await Until(() => host.Disconnected);
        Assert.Null(exited);
        main.Close();
        await Until(() => exited is not null);
    });
}
