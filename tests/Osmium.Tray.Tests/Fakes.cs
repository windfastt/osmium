using System.Collections.Concurrent;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Desktop.Shell;
using Osmium.Tray.Host;
using Osmium.Tray.Host.Tray;
using Osmium.Tray.Host.Window;

namespace Osmium.Tray.Tests;

/// <summary>The tray's tests share the log and the data folders' override, so they run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TrayCollection
{
    public const string Name = "tray";
}

internal static class TaskResults
{
    /// <summary>The result of a task the test has already seen complete (pumped on the tray loop).</summary>
    public static T Completed<T>(this Task<T> task)
    {
        Assert.True(task.IsCompleted, "The task has not completed.");
        return task.GetAwaiter().GetResult();
    }
}

/// <summary>A folder for one test under the test's output folder (never the user's data).</summary>
internal static class Work
{
    public static string Root { get; } = Path.Combine(AppContext.BaseDirectory, "test-work");

    static Work() => AppPaths.Override = Path.Combine(Root, "appdata");

    /// <summary>Points the data folders at the test's own folder (done once for the whole run).</summary>
    public static void Isolate() => _ = Root;

    public static string NewFolder()
    {
        Isolate();
        string dir = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}

/// <summary>The link's server for tests: connections are made by <see cref="FakeStarter"/>'s windows.</summary>
internal sealed class FakeListener : ILinkListener
{
    private Action<LinkPeer>? _connected;
    public string Name => "Osmium.Test.link";
    public List<string> Events { get; } = [];
    public bool Listening => _connected is not null;

    public void Start(Action<LinkPeer> connected) { _connected = connected; lock (Events) Events.Add("listen"); }

    /// <summary>A window process connects (after the pipe's peer checks).</summary>
    public void Connect(LinkPeer peer) => (_connected ?? throw new InvalidOperationException("Not listening."))(peer);

    public void Dispose() { }
}

/// <summary>A window process in tests.</summary>
internal sealed class FakeProcess(int id, FakeStarter starter) : IWindowProcess
{
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Id => id;
    public Task Exited => _exited.Task;
    public bool Terminated { get; private set; }
    public FakeWindow? Window { get; set; }

    public void Terminate()
    {
        Terminated = true;
        starter.Record($"terminate {id}");
        Exit();
    }

    /// <summary>The process ends (its link closes first).</summary>
    public void Exit()
    {
        Window?.CloseLink();
        _exited.TrySetResult();
    }

    public void Dispose() { }
}

/// <summary>
/// Starts fake window processes. Each start makes a process and, unless <see cref="Behaviour"/> says otherwise, a
/// <see cref="FakeWindow"/> that connects at once over an in-memory link and answers like the real window.
/// </summary>
internal sealed class FakeStarter(FakeListener listener) : IWindowStarter
{
    private int _nextId = 1000;
    private readonly List<string> _log = [];

    /// <summary>What a started process does: connect (the default), never connect, or fail to start (null process).</summary>
    public Func<FakeProcess, FakeWindow?>? Behaviour { get; set; }

    /// <summary>Starts fail (return null).</summary>
    public bool Fail { get; set; }

    public List<FakeProcess> Processes { get; } = [];
    public IReadOnlyList<string> Log { get { lock (_log) return _log.ToList(); } }

    public void Record(string line) { lock (_log) _log.Add(line); }

    public IWindowProcess? Start(string linkName, LinkMode mode)
    {
        Record($"start {linkName} (listening: {listener.Listening})");
        if (Fail) return null;
        var p = new FakeProcess(++_nextId, this);
        Processes.Add(p);
        p.Window = Behaviour is null ? FakeWindow.ConnectNow(listener, p) : Behaviour(p);
        return p;
    }

    public IWindowProcess? Attach(int processId)
    {
        Record($"attach {processId}");
        var p = new FakeProcess(processId, this);
        Processes.Add(p);
        return p;
    }

    public void AllowForeground(int processId) => Record($"foreground {processId}");
}

/// <summary>
/// A window process's end of the link for tests: says hello, keeps the state it is sent, records the tray's requests in
/// order and answers them from scripted queues (with the safe outcome when nothing is scripted), answers heartbeats
/// unless <see cref="Hung"/>, and exits on <see cref="ExitWindow"/>.
/// </summary>
internal sealed class FakeWindow
{
    private readonly ILinkTransport _transport;
    private readonly FakeProcess? _process;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<LinkMessage>> _pending = new();
    private readonly List<LinkMessage> _received = [];
    private long _nextId = 100;

    private FakeWindow(ILinkTransport transport, FakeProcess? process)
    {
        _transport = transport;
        _process = process;
    }

    /// <summary>A window that connects at once and greets the tray.</summary>
    public static FakeWindow ConnectNow(FakeListener listener, FakeProcess process, Hello? hello = null)
    {
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        var w = new FakeWindow(window, process);
        listener.Connect(new LinkPeer(tray, process.Id));
        w.Start(hello ?? new Hello(LinkProtocol.Version, LinkClient.Build, LinkMode.Normal, process.Id));
        return w;
    }

    /// <summary>A window on an already connected transport (another process id, for adoption and busy cases).</summary>
    public static FakeWindow On(ILinkTransport window, Hello hello)
    {
        var w = new FakeWindow(window, null);
        w.Start(hello);
        return w;
    }

    public Queue<bool> Answers { get; } = new();
    public Queue<string?> Passwords { get; } = new();
    public Queue<IReadOnlyList<string>> Picks { get; } = new();
    public IReadOnlyList<string> UnsavedPages { get; set; } = [];

    /// <summary>The window's UI thread stopped: heartbeats and questions get no answer.</summary>
    public bool Hung { get; set; }

    /// <summary>The exit request is read but the process does not end.</summary>
    public bool IgnoreExit { get; set; }

    /// <summary>Questions are held (not answered) until released, so they stay pending.</summary>
    public bool HoldQuestions { get; set; }

    public bool Closed { get; private set; }
    public Welcome? Welcome { get; private set; }
    public bool Refused => Welcome is { Accepted: false } || GotBusy;
    public bool GotBusy { get; private set; }

    /// <summary>Every message received, in order.</summary>
    public IReadOnlyList<LinkMessage> Received { get { lock (_received) return _received.ToList(); } }

    /// <summary>The tray's requests received (not state, replies or heartbeats), in order, as kinds with details.</summary>
    public IReadOnlyList<string> Requests => Received.Where(m => m.ReplyTo is null && m is ShowPage or OpenArchive or AddPaths or AskQuestion
        or AskPasswordRequest or PickRequest or ExitWindow or UnsavedPagesRequest).Select(Describe).ToList();

    private static string Describe(LinkMessage m) => m switch
    {
        ShowPage s => "show " + s.Page + (s.Select is null ? "" : " / " + s.Select),
        OpenArchive o => "open " + o.Path,
        AddPaths a => "add " + string.Join(" | ", a.Paths),
        AskQuestion q => "ask " + q.Text,
        AskPasswordRequest p => "password " + p.Prompt,
        PickRequest p => "pick " + p.Kind,
        ExitWindow => "exit",
        UnsavedPagesRequest => "unsaved",
        _ => LinkCodec.KindOf(m),
    };

    private void Start(Hello hello)
    {
        _ = Task.Run(async () =>
        {
            await _transport.SendAsync(hello);
            await ReadAsync();
        });
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _transport.ReceiveAsync() is { } m)
            {
                lock (_received) _received.Add(m);
                if (m is Welcome w) { Welcome = w; if (!w.Accepted) break; continue; }
                if (m is Busy) { GotBusy = true; break; }
                if (m.ReplyTo is { } to) { if (_pending.TryRemove(to, out var tcs)) tcs.TrySetResult(m); continue; }
                if (m is ExitWindow) { if (IgnoreExit) continue; _process?.Exit(); break; }
                var reply = Answer(m);
                if (reply is not null) await _transport.SendAsync(reply with { Id = Interlocked.Increment(ref _nextId), ReplyTo = m.Id });
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or System.Threading.Channels.ChannelClosedException) { }
        Closed = true;
        foreach (var p in _pending.Values) p.TrySetCanceled();
    }

    private LinkMessage? Answer(LinkMessage m)
    {
        if (Hung && m is Heartbeat or AskQuestion or AskPasswordRequest or PickRequest) return null;
        if (HoldQuestions && LinkProtocol.IsQuestion(m)) return null;
        lock (Answers)
            return m switch
            {
                Heartbeat => new HeartbeatReply(),
                ShowPage or OpenArchive or AddPaths => new Done(),
                AskQuestion => new AskQuestionReply(Answers.Count > 0 && Answers.Dequeue()),
                AskPasswordRequest => new PasswordAnswer(Passwords.Count > 0 ? Passwords.Dequeue() : null),
                PickRequest => new PickReply(Picks.Count > 0 ? Picks.Dequeue() : []),
                UnsavedPagesRequest => new NamesReply(UnsavedPages),
                RunningOperationsRequest => new NamesReply([]),
                _ => null,
            };
    }

    /// <summary>Sends a request of the window's and waits for the tray's reply.</summary>
    public async Task<LinkMessage> RequestAsync(LinkMessage request)
    {
        long id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<LinkMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        await _transport.SendAsync(request with { Id = id });
        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Sends a message of the window's that gets no reply.</summary>
    public Task SendAsync(LinkMessage message) => _transport.SendAsync(message with { Id = Interlocked.Increment(ref _nextId) });

    /// <summary>The window's link closes (its process ends or crashes).</summary>
    public void CloseLink() => _ = _transport.DisposeAsync();
}

/// <summary>A tray host with fakes around it: the loop, the icon, the platform, the window process and its link.</summary>
internal sealed class TrayRig : IDisposable
{
    public ManualTrayLoop Loop { get; } = new();
    public RecordingTrayIcon Icon { get; } = new();
    public RecordingPlatform Platform { get; } = new();
    public FakeListener Listener { get; } = new();
    public FakeStarter Starter { get; }
    public WindowLauncher Launcher { get; }
    public TrayHost Host { get; }
    public string Folder { get; } = Work.NewFolder();

    public TrayRig(Action<OsmiumSettings>? configure = null, AppCommand? command = null, IWindow? window = null, LinkMode mode = LinkMode.Normal,
        Func<string, SettingsStore>? store = null)
    {
        Starter = new FakeStarter(Listener);
        Launcher = new WindowLauncher(Loop, Starter, Listener, mode);
        var settings = new OsmiumSettings();
        configure?.Invoke(settings);
        Host = new TrayHost(store?.Invoke(Folder) ?? new SettingsStore(Path.Combine(Folder, "settings.json")), settings, command ?? new AppCommand("tray"), null, new TrayParts(Loop, Icon, Platform), _ => window ?? Launcher);
        if (window is null) Launcher.Attach(Host);
        Loop.Post(Host.Start);
        Loop.Pump();
    }

    /// <summary>The fake window of the last process started.</summary>
    public FakeWindow Window => Starter.Processes[^1].Window!;

    public ITrayEvents Events => Host;

    /// <summary>Pumps until <paramref name="done"/> holds; fails the test after 10 s.</summary>
    public void Until(Func<bool> done, string what) => Assert.True(Loop.PumpUntil(done), "Timed out waiting: " + what);

    public void Dispose()
    {
        Host.Dispose();
        TestFolder.Delete(Folder);
    }
}
