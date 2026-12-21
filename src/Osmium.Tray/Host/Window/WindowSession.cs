using System.Threading.Channels;
using Osmium.Core.Codecs.Native;
using Osmium.Core.Planning;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;

namespace Osmium.Tray.Host.Window;

/// <summary>
/// The tray's end of one connection to a window process: the handshake, the whole state on connect (one message per
/// part, each list paged), the changes pushed after it, the window's requests carried out by the host, and the tray's
/// own requests with their replies. Messages are sent in the order they are made, by one writer; a message over the
/// size limit is logged with its kind and size and not sent (the link stays up). Everything but the reader and the
/// writer runs on the tray's thread.
/// </summary>
internal sealed class WindowSession
{
    private readonly TrayHost _host;
    private readonly WindowLauncher _launcher;
    private readonly ITrayLoop _loop;
    private readonly ILinkTransport _transport;
    private readonly Channel<LinkMessage> _out = Channel.CreateUnbounded<LinkMessage>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<long, (LinkMessage Request, TaskCompletionSource<LinkMessage?> Done)> _pending = [];
    private readonly LinkMode _mode;
    private long _nextId;
    private bool _closed;

    /// <summary>Tests: called with the kind and size of a message over the limit instead of only logging it.</summary>
    internal static Action<string, long>? Oversized;

    public WindowSession(TrayHost host, WindowLauncher launcher, ITrayLoop loop, LinkPeer peer, LinkMode mode)
    {
        _host = host;
        _launcher = launcher;
        _loop = loop;
        _transport = peer.Transport;
        ProcessId = peer.ProcessId;
        _mode = mode;
        LastBeat = loop.Now;
    }

    public int ProcessId { get; }

    /// <summary>When the window's UI thread last answered a heartbeat (or the link started).</summary>
    public DateTime LastBeat { get; private set; }

    /// <summary>Whether a question, password prompt or picker waits for the window's answer.</summary>
    public bool QuestionPending => _pending.Values.Any(p => LinkProtocol.IsQuestion(p.Request));

    /// <summary>Whether the window was refused at the handshake (another version, or self-test from a normal tray).</summary>
    public bool Refused { get; private set; }

    /// <summary>Whether a question was pending when the link closed (it got its safe outcome then).</summary>
    public bool QuestionPendingAtClose { get; private set; }

    /// <summary>Whether any request of the tray's waits for an answer.</summary>
    public bool Busy => _pending.Count > 0;

    /// <summary>Raised on the tray thread once the window said hello and was accepted, after the state was queued.</summary>
    public event Action<WindowSession>? Welcomed;

    /// <summary>Raised on the tray thread once when the link closed (the window ended, crashed or was refused).</summary>
    public event Action<WindowSession>? Closed;

    /// <summary>Starts reading and writing. Call on the tray thread.</summary>
    public void Start()
    {
        _ = WriteLoopAsync();
        _ = ReadLoopAsync();
    }

    /// <summary>Sends a request and completes with the window's reply, or with the request's safe outcome when the
    /// link closes first (null for requests without one).</summary>
    public Task<LinkMessage?> RequestAsync(LinkMessage request)
    {
        var done = new TaskCompletionSource<LinkMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_closed) { done.SetResult(LinkProtocol.SafeOutcome(request)); return done.Task; }
        long id = ++_nextId;
        _pending[id] = (request, done);
        Send(request with { Id = id });
        return done.Task;
    }

    /// <summary>Sends a message that gets no reply.</summary>
    public void Post(LinkMessage message)
    {
        if (!_closed) Send(message with { Id = ++_nextId });
    }

    /// <summary>Sends a heartbeat; the reply updates <see cref="LastBeat"/>.</summary>
    public void Beat() => _ = BeatAsync();

    private async Task BeatAsync()
    {
        if (await RequestAsync(new Heartbeat()) is HeartbeatReply) LastBeat = _loop.Now;
    }

    /// <summary>Gives every pending request its safe outcome (the window stopped responding or ended).</summary>
    public void FailPending()
    {
        var pending = _pending.Values.ToList();
        _pending.Clear();
        foreach (var (request, done) in pending) done.TrySetResult(LinkProtocol.SafeOutcome(request));
    }

    /// <summary>Closes the link (the process is ending, or the window was refused).</summary>
    public void Close()
    {
        if (_closed) return;
        _closed = true;
        QuestionPendingAtClose = QuestionPending;
        _out.Writer.TryComplete();
        FailPending();
        Closed?.Invoke(this);
    }

    private void Send(LinkMessage message) => _out.Writer.TryWrite(message);

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var m in _out.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try { await _transport.SendAsync(m).ConfigureAwait(false); }
                catch (LinkMessageTooLargeException e)
                {
                    // A bug in the sender: logged with the kind and size only, never sent; the link stays up.
                    AppLog.Error("A link message was too large and was not sent: " + e.Message);
                    Oversized?.Invoke(e.Kind, e.Bytes);
                    _loop.Post(() => { if (_pending.Remove(m.Id, out var p)) p.Done.TrySetResult(LinkProtocol.SafeOutcome(p.Request)); });
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            AppLog.Warn("The link to the window process could not be written: " + e.Message);
            _loop.Post(Close);
        }
        finally { await _transport.DisposeAsync().ConfigureAwait(false); }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            var hello = await _transport.ReceiveAsync().ConfigureAwait(false);
            _loop.Post(() => OnHello(hello));
            while (await _transport.ReceiveAsync().ConfigureAwait(false) is { } m)
                _loop.Post(() => OnMessage(m));
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidDataException or ObjectDisposedException or NotSupportedException)
        {
            // An unknown kind or a malformed message closes the link (the body is never logged).
            AppLog.Warn("The link to the window process closed: " + e.GetType().Name + (e is System.Text.Json.JsonException ? " (a message Osmium does not know)" : ": " + e.Message));
        }
        _loop.Post(Close);
    }

    private void OnHello(LinkMessage? message)
    {
        if (_closed) return;
        string? refusal = message switch
        {
            Hello h when h.Protocol != LinkProtocol.Version || h.Build != LinkClient.Build =>
                $"{LinkRefusal.Version}: the window process is {h.Build} (protocol {h.Protocol}), this one {LinkClient.Build} (protocol {LinkProtocol.Version})",
            Hello { Mode: LinkMode.SelfTest } when _mode != LinkMode.SelfTest =>
                $"{LinkRefusal.Mode}: a window process asked for self-test mode from Osmium running normally",
            Hello => null,
            null => "the window process closed the link before its greeting",
            _ => "the window process did not start with a greeting (" + LinkCodec.KindOf(message) + ")",
        };
        if (refusal is not null)
        {
            AppLog.Error("A window process was refused: " + refusal);
            Refused = true;
            Send(new Welcome(false, _mode, refusal));
            Close();
            return;
        }
        Send(new Welcome(true, _mode, null));
        SendState();
        Welcomed?.Invoke(this);
    }

    /// <summary>The whole state, one part after another, each list paged; changes follow as they happen.</summary>
    private void SendState()
    {
        foreach (var page in _host.JobPages()) Send(page);
        Send(new HistoryPage([]));
        Send(_host.SettingsForWindow());
        Send(_host.StagingPageNow());
        foreach (var page in _host.WatchFolderPages()) Send(page);
        Send(new ClusterStateMessage(_host.ClusterStateNow()));
        Send(new StatusLine(_host.StatusNow()));
        foreach (var page in _host.LogPages()) Send(page);
        Send(new StateComplete());
        _host.Pushed += Push;
        Closed += _ => _host.Pushed -= Push;
    }

    private void Push(LinkMessage message) => Post(message);

    private void OnMessage(LinkMessage m)
    {
        if (_closed) return;
        if (m.ReplyTo is { } to)
        {
            if (_pending.Remove(to, out var p)) p.Done.TrySetResult(m);
            return;
        }
        _ = HandleAsync(m);
    }

    private async Task HandleAsync(LinkMessage m)
    {
        LinkMessage? reply;
        try { reply = await AnswerAsync(m); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Every request gets an answer, so the window never waits for one that will not come; the reason is the
            // exception's message (never the request's body).
            AppLog.Error($"A request from the window failed ({LinkCodec.KindOf(m)}): {e.Message}");
            reply = new Failed(e.Message);
        }
        if (reply is not null && !_closed) Send(reply with { Id = ++_nextId, ReplyTo = m.Id });
    }

    /// <summary>Carries out one request of the window's; the reply, or null for kinds that get none.</summary>
    private async Task<LinkMessage?> AnswerAsync(LinkMessage m)
    {
        switch (m)
        {
            case EnqueueJob e:
                return new EnqueueReply(_host.Enqueue(e.Request));
            case ControlJob c:
                _host.Control(c.Action, c.Job);
                return null;
            case JobLogRequest r:
                return JobLog(r);
            case ApplySettings a:
                return _host.ApplySettings(a.Change);
            case RepairExplorer:
                return _host.ApplyIntegration(_host.Settings) ? new Done() : new Failed("Explorer integration could not be registered. The log says why.");
            case LoadRules:
                if (!File.Exists(AppPaths.RulesFile)) return new RulesText(new RuleSet().ToJson());
                if (new FileInfo(AppPaths.RulesFile).Length > LinkProtocol.MaxMessage / 2) return new Failed("rules.json is too large to edit here.");
                return new RulesText(await File.ReadAllTextAsync(AppPaths.RulesFile));
            case SaveRules s:
                var rules = RuleSet.Parse(s.Json, RuleSet.LayerGlobal);
                rules.Save(AppPaths.RulesFile);
                _host.LoadRules();
                _host.RulesSaved();
                return new Done();
            case SaveClusterKey k:
                return _host.SaveClusterKey(k.Key) is { } problem ? new Failed(problem) : new Done();
            case RevealClusterKey:
                return new ClusterKeyReply(_host.Settings.Cluster.ClusterKey);
            case FindWorkers:
                return new NamesReply(await _host.FindWorkersAsync());
            case StagingDecision d:
                _host.DecideStaging(d.Item, d.Finish);
                return new Done();
            case CachedPasswordRequest c:
                return new CachedPasswordReply(_host.CachedPassword(c.Path));
            case RememberPassword r:
                _host.RememberPassword(r.Path, r.Password);
                return null;
            case ForgetPassword f:
                _host.ForgetPassword(f.Path);
                return null;
            case NotifyRequest n:
                _host.Notify(n.Kind, n.Title, n.Body, n.Tag);
                return null;
            case FingerprintRequest:
                // Reading the fingerprint fixes the encoders: they are chosen first (the setting, the crash marker).
                _host.Jobs.ChooseEncoders();
                return new TextReply(Desktop.AboutInfo.EngineFingerprint());
            case EncodersRequest:
                // The window's Lab compresses with the encoders the jobs use: chosen here first, as for the fingerprint.
                _host.Jobs.ChooseEncoders();
                return new EncodersReply(NativeEncoders.Mode == EncoderMode.Managed ? NativeEncoders.StatusMessage : null);
            case ExitAppRequest x:
                _host.ExitApp(x.Confirm);
                return null;
            case MayExitRequest:
                return new MayExitReply(_launcher.MayExit(this));
            case SelfTestRequest st:
                return _mode == LinkMode.SelfTest && _host.SelfTestHandler is { } selfTest
                    ? selfTest(st)
                    : new Failed("Self-test requests are taken only in a self-test run.");
            case WindowLog w:
                foreach (var e in w.Entries.Take(LinkProtocol.MaxLeftOutLines * 10))
                    AppLog.Add(LinkLimits.Cap(e with { Message = "window: " + e.Message }));
                return null;
            default:
                AppLog.Warn("The window sent a message the tray does not take: " + LinkCodec.KindOf(m));
                return null;
        }
    }

    /// <summary>Page <see cref="JobLogRequest.Page"/> of a job's log: lines capped, pages of at most
    /// <see cref="LinkProtocol.MaxPage"/> bytes.</summary>
    private JobLogReply JobLog(JobLogRequest r)
    {
        var lines = _host.Jobs.GetLog(r.Job).Select(l => LinkProtocol.Cap(l, LinkProtocol.MaxLogMessage)).ToList();
        int start = 0;
        for (int page = 0; ; page++)
        {
            int end = start, bytes = 0;
            while (end < lines.Count)
            {
                int size = System.Text.Encoding.UTF8.GetByteCount(lines[end]) * 2 + 8;
                if (end > start && bytes + size > LinkProtocol.MaxPage) break;
                bytes += size;
                end++;
            }
            if (page >= r.Page || end >= lines.Count) return new JobLogReply(lines[start..end], end >= lines.Count);
            start = end;
        }
    }
}
