using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using Osmium.Desktop.Link;
using Osmium.Ui.Host;
using Osmium.Ui.Shell;

namespace Osmium.Ui.SelfTest;

/// <summary>
/// The window process's half of <c>Osmium.App.exe --selftest-ui &lt;dir&gt; [dark]</c>: runs the steps of every page
/// against the real host (over an isolated link to a tray process in self-test mode), captures each page and dialog,
/// and writes <c>manifest.json</c> (<c>manifest-dark.json</c>) through <see cref="SelfTestManifest"/> and
/// <c>selftest.log</c>. Page steps go in the partial hooks below, each in its own file; they leave the main window
/// hosted at <see cref="MainClient"/> on the Compress page (<see cref="SelfTestContext.RestoreMain"/>). Screenshot ids
/// and captions are a contract: the product page's gallery imports several of them.
/// </summary>
internal static partial class SelfTest
{
    /// <summary>The main window's client size in the self-test.</summary>
    internal static readonly Avalonia.Size MainClient = new(1040, 760);

    internal static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(120), LabTimeout = TimeSpan.FromSeconds(120),
        WorkTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Compress page steps; run after the "Archives page" step.</summary>
    static partial void CompressSteps(SelfTestContext ctx);
    /// <summary>Archives page steps; run right after <see cref="CompressSteps"/>.</summary>
    static partial void ArchiveSteps(SelfTestContext ctx);
    /// <summary>Steps for the other pages; run after the "Log page" step.</summary>
    static partial void PageSteps(SelfTestContext ctx);
    /// <summary>Layout checks; run after the "About dialog" step.</summary>
    static partial void LayoutSteps(SelfTestContext ctx);

    /// <summary>Set for a run in a real window process on Windows: shots capture the real windows and the UI thread is
    /// pumped through the platform's message loop (headless, it only runs the dispatcher's jobs and captures nothing).</summary>
    internal static bool Live { get; set; }

    /// <summary>Runs every step; the exit code is 0 when none failed. <paramref name="host"/> is the window half of
    /// the isolated self-test link.</summary>
    public static int Run(HostLink host, string outDir, bool dark) => Run(host, outDir, dark, out _);

    private static int Run(HostLink host, string outDir, bool dark, out SelfTestContext context)
    {
        Directory.CreateDirectory(outDir);
        // The run's own temporary folder (the sample folder among it), inside the run's output, deleted at the end.
        var temp = Path.Combine(Path.GetFullPath(outDir), "work-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(temp);
        var ctx = context = new SelfTestContext(host, dark, temp, outDir);
        Ui.Unattended = m => ctx.Problem("message box: " + m);
        try
        {
            WindowSteps(ctx);
            CompressSteps(ctx);
            ArchiveSteps(ctx);
            PageSteps(ctx);
            DialogSteps(ctx);
            LayoutSteps(ctx);
            ProcessSteps(ctx);
        }
        finally
        {
            ctx.Finish();
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return ctx.Failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// The accessibility probe's run. <c>shell</c>: the main window and the kit's two specimen windows ("Osmium kit a"
    /// and "b"). <c>compress</c> and <c>archives</c>: that page's self-test steps run, and the window stays as they leave
    /// it (the Compress page with the sample files; the nested archive open in docs on the Archives page). Any other
    /// name: the main window on that page. When it is ready, the file <c>probe-ready</c> appears in
    /// <paramref name="outDir"/>; the process then waits (it never lingers out) until the probe ends it.
    /// </summary>
    internal static void ShowForProbe(HostLink host, string outDir, string page)
    {
        Live = OperatingSystem.IsWindows();
        _ = host.BeginOperation("Accessibility probe");
        Directory.CreateDirectory(outDir);
        var until = DateTime.UtcNow.AddSeconds(30);
        var ctx = new SelfTestContext(host, false, Path.Combine(Path.GetFullPath(outDir), "work"), outDir);
        Directory.CreateDirectory(ctx.TempDir);
        while (FirstFrames().Count == 0 && DateTime.UtcNow < until) ctx.Pump();
        Ui.Unattended = m => AppLog.Info("Accessibility probe: a message was answered No: " + m);
        switch (page)
        {
            case "shell":
                ctx.HostMain();
                foreach (var part in new[] { 1, 2 })
                    new Window
                    {
                        Width = 1040, Height = 740, Title = "Osmium kit " + (part == 1 ? "a" : "b"),
                        Content = new ScrollViewer { Content = new Kit.Specimen(part) },
                    }.Show();
                break;
            case "compress":
                CompressSteps(ctx);
                break;
            case "archives":
                ArchiveSteps(ctx);
                ctx.Main.Navigate(PageNames.Archives);
                break;
            default:
                ctx.HostMain().Navigate(PageNames.All.FirstOrDefault(p => string.Equals(p, page, StringComparison.OrdinalIgnoreCase)) ?? PageNames.Compress);
                break;
        }
        ctx.Pump();
        File.WriteAllLines(Path.Combine(outDir, "probe-steps.log"), ctx.Lines);
        File.WriteAllText(Path.Combine(outDir, "probe-ready"), page + "\n");
    }

    /// <summary>
    /// The run in a real window process started by a tray process in self-test mode: every step, then the hand-over
    /// (the window's failure count and the queued tray checks), then the window process exits. The tray process runs
    /// its checks and ends the run.
    /// </summary>
    internal static void RunLinked(HostLink host, WindowHost life, string outDir, bool dark)
    {
        Live = OperatingSystem.IsWindows();
        // The steps close and reopen the main window: the process must not linger out meanwhile.
        using var running = host.BeginOperation("Self-test");
        // The tray process opens the main window as a forwarded show does; the steps start once its first frame is
        // there, so the show never lands in the middle of a step.
        var until = DateTime.UtcNow.AddSeconds(30);
        var idle = new SelfTestContext(host, dark, outDir, outDir);
        while (FirstFrames().Count == 0 && DateTime.UtcNow < until) idle.Pump();
        int code = Run(host, outDir, dark, out var ctx);
        string handOver = string.Join("\n", [ctx.Failures.ToString(System.Globalization.CultureInfo.InvariantCulture), .. ctx.Tray.Queued]);
        var sent = host.RequestAsync(new SelfTestRequest("hand-over", handOver));
        try { ctx.WaitFor(() => sent.IsCompleted, TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { AppLog.Error("Self-test: the tray process did not take the hand-over."); }
        _ = life.ExitAsync(code);
    }
}

/// <summary>What the self-test's steps get: the host, the main window, the sample data, and the step runner.</summary>
internal sealed class SelfTestContext
{
    private readonly List<string> _log = [];
    private readonly List<SelfTestManifest.Shot> _shots = [];
    private readonly List<string> _problems = [];
    private readonly string _outDir;
    private MainWindow? _main;

    internal SelfTestContext(HostLink host, bool dark, string tempDir, string outDir)
    {
        App = host;
        Host = host;
        Dark = dark;
        TempDir = tempDir;
        _outDir = outDir;
        Tray = new SelfTestTray(this);
    }

    /// <summary>The window half of the host (also <see cref="Host"/>).</summary>
    public HostLink App { get; }
    public HostLink Host { get; }

    /// <summary>The main window, hosted at <see cref="SelfTest.MainClient"/>.</summary>
    public MainWindow Main
    {
        get
        {
            if (_main is { } open) return open;
            var w = Host.EnsureMain();
            w.Closed += (_, _) => { if (ReferenceEquals(_main, w)) _main = null; };
            return _main = w;
        }
    }

    public bool Dark { get; }
    /// <summary>"light" or "dark", as the manifest names it.</summary>
    public string Theme => Dark ? "dark" : "light";
    /// <summary>The self-test's own temporary folder, deleted at the end.</summary>
    public string TempDir { get; }
    /// <summary>The generated sample folder.</summary>
    public string SampleFolder { get; internal set; } = "";
    /// <summary>The files in <see cref="SampleFolder"/>, sorted by name.</summary>
    public IReadOnlyList<string> SampleFiles { get; internal set; } = [];
    /// <summary>The archive the compression job wrote; null when the job did not complete.</summary>
    public string? JobArchive { get; internal set; }
    public Guid? JobId { get; internal set; }
    /// <summary>Steps that failed so far.</summary>
    public int Failures { get; private set; }

    /// <summary>The checks that run in the tray process after the hand-over, queued by name.</summary>
    public SelfTestTray Tray { get; }

    /// <summary>Runs one step: "ok" in the log, or "FAIL" with what went wrong (an exception or a message box). True
    /// when it passed.</summary>
    public bool Step(string name, Action action) => Step(name, () => { action(); return Task.CompletedTask; }).GetAwaiter().GetResult();

    /// <summary>Runs one asynchronous step, pumping the UI thread until it completes.</summary>
    public async Task<bool> Step(string name, Func<Task> action)
    {
        int before = _problems.Count;
        try
        {
            await action();
            if (_problems.Count == before) { _log.Add("ok    " + name); return true; }
            Fail(name, string.Join("; ", _problems.Skip(before)));
        }
        catch (Exception e) { Fail(name, e.Message); }
        return false;
    }

    private void Fail(string name, string why)
    {
        Failures++;
        _log.Add($"FAIL  {name}: {why}");
    }

    /// <summary>A step that cannot run here, and why (not a failure).</summary>
    public void Skip(string name, string why) => _log.Add($"skip  {name}: {why}");

    /// <summary>A remark in the log (never a failure).</summary>
    public void Note(string text) => _log.Add($"note  {text}");

    internal void Problem(string text) => _problems.Add(text);

    /// <summary>Captures <paramref name="c"/> (a window's client area, or a control in it) to &lt;id&gt;.png
    /// (&lt;id&gt;-dark.png in the dark run) and lists it in the manifest with <paramref name="caption"/>.</summary>
    public void Shoot(Control c, string id, string caption) => Shoot(c, id, caption, frame: false, review: false);

    /// <summary>Captures <paramref name="w"/> with its title bar and border (the <c>chrome-*</c> shots).</summary>
    public void ShootChrome(Window w, string id, string caption) => Shoot(w, id, caption, frame: true, review: false);

    /// <summary>Captures <paramref name="c"/> into the <c>review</c> folder for the visual review only: never listed in
    /// the manifests, which feed the product page.</summary>
    public void ShootForReview(Control c, string id) => Shoot(c, id, "", frame: false, review: true);

    private void Shoot(Control c, string id, string caption, bool frame, bool review)
    {
        string file = id + (Dark ? "-dark" : "") + ".png";
        int w = (int)c.Bounds.Width, h = (int)c.Bounds.Height;
        if (SelfTest.Live && OperatingSystem.IsWindows())
        {
            Settle();
            string folder = review ? Path.Combine(_outDir, "review") : _outDir;
            Directory.CreateDirectory(folder);
            if (Capture.Shoot(c, Path.Combine(folder, file), frame ? Capture.Area.Frame : Capture.Area.Client, out var problem) is not { } size)
            {
                Problem($"{id} was not captured: {problem}");
                return;
            }
            (w, h) = size;
        }
        if (!review) _shots.Add(new SelfTestManifest.Shot(file, w, h, Theme, caption));
    }

    /// <summary>A shot the tray process writes into the output folder (<paramref name="action"/>: shoot-tray-menu or
    /// shoot-tray-frames), listed in the manifest.</summary>
    public void ShootTray(string action, string id, string caption)
    {
        string file = id + (Dark ? "-dark" : "") + ".png";
        var asked = Host.RequestAsync(new SelfTestRequest(action, file));
        WaitFor(() => asked.IsCompleted, TimeSpan.FromSeconds(30));
        if (asked.IsCompletedSuccessfully && asked.Result is TextReply { Text: var text } && text.Split(' ') is [var a, var b]
            && int.TryParse(a, System.Globalization.CultureInfo.InvariantCulture, out int w) && int.TryParse(b, System.Globalization.CultureInfo.InvariantCulture, out int h))
            _shots.Add(new SelfTestManifest.Shot(file, w, h, Theme, caption));
        else Problem($"{id}: the tray process did not capture it ({(asked.IsCompletedSuccessfully ? (asked.Result as Failed)?.Reason : null) ?? "no answer"})");
    }

    /// <summary>Lets layout and rendering finish before a capture.</summary>
    private void Settle()
    {
        var until = DateTime.UtcNow.AddMilliseconds(350);
        while (DateTime.UtcNow < until) Pump();
    }

    /// <summary>Shows the main window at <see cref="SelfTest.MainClient"/> on the Compress page.</summary>
    public MainWindow HostMain()
    {
        Main.Width = SelfTest.MainClient.Width;
        Main.Height = SelfTest.MainClient.Height;
        Main.Show();
        RestoreMain();
        return Main;
    }

    /// <summary>Puts the main window back on the Compress page.</summary>
    public void RestoreMain() => Main.Navigate(PageNames.Compress);

    /// <summary>Waits for <paramref name="task"/>, pumping the UI thread; throws <see cref="TimeoutException"/> after
    /// <paramref name="timeout"/>.</summary>
    public void Await(Task task, TimeSpan? timeout = null) =>
        WaitFor(() => task.IsCompleted, timeout ?? SelfTest.WorkTimeout);

    /// <summary>Pumps the UI thread until <paramref name="done"/> is true; throws <see cref="TimeoutException"/> after
    /// <paramref name="timeout"/>.</summary>
    public void WaitFor(Func<bool> done, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Not done within {timeout.TotalSeconds:0} s.");
            Pump();
            if (!SelfTest.Live) Thread.Sleep(10);
        }
    }

    /// <summary>Runs the UI thread's pending work: in a live run, the platform's messages for a moment too (input,
    /// layout, rendering and the link's replies), through a nested dispatcher frame.</summary>
    public void Pump()
    {
        if (!SelfTest.Live)
        {
            Dispatcher.UIThread.RunJobs();
            return;
        }
        var frame = new DispatcherFrame();
        DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromMilliseconds(15));
        Dispatcher.UIThread.PushFrame(frame);
    }

    /// <summary>The log's lines so far.</summary>
    internal IReadOnlyList<string> Lines => _log;

    /// <summary>Writes the log and the manifest.</summary>
    internal void Finish()
    {
        File.WriteAllLines(Path.Combine(_outDir, Dark ? "selftest-dark.log" : "selftest.log"), _log);
        string version = typeof(SelfTest).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        SelfTestManifest.Write(Path.Combine(_outDir, Dark ? "manifest-dark.json" : "manifest.json"), Theme, version,
            Desktop.AboutInfo.EngineFingerprint(), _shots);
    }
}

/// <summary>
/// The tray-side checks a window step queues by name with its data. The tray process runs them in order once the
/// window's harness has handed over: <see cref="KillWindowWithPendingQuestion"/> while the window process lives, the
/// others after it has exited. Their lines go to the self-test log under the queuing step.
/// </summary>
internal sealed class SelfTestTray(SelfTestContext ctx)
{
    private readonly List<(string Check, string Data)> _queue = [];

    /// <summary>The checks queued so far, in order ("name: data").</summary>
    public IReadOnlyList<string> Queued => _queue.Select(q => q.Check + ": " + q.Data).ToList();

    private void Queue(string check, string data)
    {
        _queue.Add((check, data));
        ctx.Note($"queued for the tray: {check}");
    }

    public void KillWindowWithPendingQuestion(Guid jobId) => Queue(nameof(KillWindowWithPendingQuestion), jobId.ToString());
    public void ExpectClipboardFiles(IReadOnlyList<string> paths) => Queue(nameof(ExpectClipboardFiles), string.Join("|", paths));
    public void ExpectFilesExist(IReadOnlyList<string> paths) => Queue(nameof(ExpectFilesExist), string.Join("|", paths));
    public void RunExitCleanup() => Queue(nameof(RunExitCleanup), "");
    public void ExpectFilesGone(IReadOnlyList<string> paths) => Queue(nameof(ExpectFilesGone), string.Join("|", paths));
    public void ExpectKept(string relativePath) => Queue(nameof(ExpectKept), relativePath);
}
