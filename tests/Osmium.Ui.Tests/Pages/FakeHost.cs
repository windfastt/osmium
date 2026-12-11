using Osmium.Desktop.Jobs;
using Osmium.Desktop.Link;
using Osmium.Desktop.Settings;
using Osmium.Ui.Host;

namespace Osmium.Ui.Tests.Pages;

/// <summary>
/// A tray process for page tests, over an in-memory link: it keeps settings, the cluster key and rules.json in memory,
/// answers the pages' requests the way the tray does (edited keys merged with <see cref="SettingsEdits.Apply"/>, the
/// key withheld from the settings it sends), and can change things "elsewhere" to test how pages follow.
/// </summary>
internal sealed class FakeHost
{
    private readonly ILinkTransport _t;
    private long _id = 100_000;
    private readonly object _lock = new();

    public OsmiumSettings Settings { get; private set; } = new();
    public string Rules { get; set; } = new Core.Planning.RuleSet().ToJson();
    public List<string> Workers { get; } = [];
    /// <summary>What the last load of settings.json repaired or could not use, sent with the settings.</summary>
    public List<string> Warnings { get; } = [];
    public List<LinkMessage> Received { get; } = [];
    public HostLink Link { get; }

    public FakeHost(OsmiumSettings? settings = null)
    {
        if (settings is not null) Settings = settings;
        var (tray, window) = InMemoryLinkTransport.CreatePair();
        _t = tray;
        Link = HostLink.Connect(window);
        _ = Task.Run(LoopAsync);
        PushSettings();
    }

    private Task SendAsync(LinkMessage m) => _t.SendAsync(m with { Id = Interlocked.Increment(ref _id) });

    /// <summary>Sends the settings as the tray does: without the cluster key.</summary>
    public void PushSettings()
    {
        var copy = Settings.Clone();
        bool set = !string.IsNullOrWhiteSpace(copy.Cluster.ClusterKey);
        copy.Cluster.ClusterKey = "";
        SendAsync(new SettingsState(copy, set) { Warnings = [.. Warnings] }).GetAwaiter().GetResult();
    }

    /// <summary>Changes the settings elsewhere (the tray menu, another page) and pushes them.</summary>
    public void ChangeElsewhere(Action<OsmiumSettings> change)
    {
        var s = Settings.Clone();
        change(s);
        Settings = s;
        PushSettings();
    }

    /// <summary>Sends log lines as the tray does once they are written.</summary>
    public void Log(params LogEntry[] entries) => SendAsync(new LogAppended(entries)).GetAwaiter().GetResult();

    /// <summary>Sends the log from the start, as the tray does on a new connection.</summary>
    public void LogFromStart(params LogEntry[] entries) =>
        SendAsync(new Desktop.Link.LogPage(entries) { Page = 0, Last = true }).GetAwaiter().GetResult();

    public int Count<T>() { lock (_lock) return Received.OfType<T>().Count(); }

    private async Task LoopAsync()
    {
        while (await _t.ReceiveAsync() is { } m)
        {
            lock (_lock) Received.Add(m);
            // The tray adds the window's lines to its log marked as the window's, then sends them back with the rest.
            if (m is WindowLog w) await SendAsync(new LogAppended(w.Entries.Select(e => e with { Message = "window: " + e.Message }).ToList()));
            LinkMessage? reply = m switch
            {
                ApplySettings a => Apply(a.Change),
                RevealClusterKey => new ClusterKeyReply(Settings.Cluster.ClusterKey),
                SaveClusterKey k => SaveKey(k.Key),
                LoadRules => new RulesText(Rules),
                SaveRules r => SaveRulesText(r.Json),
                FindWorkers => new NamesReply(Workers.ToList()),
                RepairExplorer => new Done(),
                FingerprintRequest => new TextReply("0000"),
                EncodersRequest => new EncodersReply(Settings.Compression.BuiltInEncodersOnly ? EncoderChoice.SettingReason : null),
                _ => null,
            };
            if (reply is not null) await _t.SendAsync(reply with { Id = Interlocked.Increment(ref _id), ReplyTo = m.Id });
        }
    }

    private LinkMessage Apply(SettingsChange change)
    {
        OsmiumSettings merged;
        try { merged = SettingsEdits.Apply(Settings, change.Working, change.EditedKeys); }
        catch (ArgumentException e) { return new ApplySettingsReply(false, [e.Message]); }
        if (!change.EditedKeys.Contains("Cluster.ClusterKey")) merged.Cluster.ClusterKey = Settings.Cluster.ClusterKey;
        Settings = merged;
        PushSettings();
        return new ApplySettingsReply(true, []);
    }

    private LinkMessage SaveKey(string key)
    {
        Settings = Settings.Clone();
        Settings.Cluster.ClusterKey = ClusterSettings.NormalizeClusterKey(key);
        PushSettings();
        return new Done();
    }

    private LinkMessage SaveRulesText(string json)
    {
        Rules = json;
        return new Done();
    }
}
