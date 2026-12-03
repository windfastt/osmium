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

    /// <summary>Runs every step; the exit code is 0 when none failed. <paramref name="host"/> is the window half of
    /// the isolated self-test link.</summary>
    public static int Run(HostLink host, string outDir, bool dark)
    {
        Directory.CreateDirectory(outDir);
        var temp = Path.Combine(Path.GetTempPath(), "osmium-selftest-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(temp);
        var ctx = new SelfTestContext(host, dark, temp, outDir);
        Ui.Unattended = m => ctx.Problem("message box: " + m);
        try
        {
            CompressSteps(ctx);
            ArchiveSteps(ctx);
            PageSteps(ctx);
            LayoutSteps(ctx);
        }
        finally
        {
            ctx.Finish();
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return ctx.Failures == 0 ? 0 : 1;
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
    public MainWindow Main => _main ??= Host.EnsureMain();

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

    /// <summary>Captures <paramref name="c"/> to &lt;id&gt;.png (&lt;id&gt;-dark.png in the dark run) and lists it in
    /// the manifest with <paramref name="caption"/>.</summary>
    public void Shoot(Control c, string id, string caption)
    {
        string file = id + (Dark ? "-dark" : "") + ".png";
        _shots.Add(new SelfTestManifest.Shot(file, (int)c.Bounds.Width, (int)c.Bounds.Height, Theme, caption));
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
            Thread.Sleep(10);
        }
    }

    /// <summary>Runs the UI thread's pending work.</summary>
    public void Pump() => Dispatcher.UIThread.RunJobs();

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
