using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Osmium.Desktop.Link;
using Osmium.Ui.Controls;
using Osmium.Ui.Dialogs;
using Osmium.Ui.Host;
using Osmium.Ui.Kit;
using Osmium.Ui.Shell;

namespace Osmium.Ui.SelfTest;

internal static partial class SelfTest
{
    /// <summary>The first frame of a cold open, at most (from the window process's start).</summary>
    internal static readonly TimeSpan ColdFirstFrameBound = TimeSpan.FromSeconds(1.0);

    /// <summary>How many GDI or USER handles five open-and-close cycles may add before they count as a leak.</summary>
    internal const int HandleSlack = 8;

    /// <summary>The shell's own steps, first: the native libraries' paths, the title bar's colours, the main window with
    /// its frame, and the cold open's time.</summary>
    private static void WindowSteps(SelfTestContext ctx)
    {
        ctx.Note($"Windows {Environment.OSVersion.Version}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} processors");
        ExactPathStep(ctx, "Native libraries load from the program folder only (at start)");
        var main = ctx.HostMain();

        ctx.Step("Title bar and border in the product's colours", () =>
        {
            ctx.Pump();
            if (!OperatingSystem.IsWindows()) return;
            WindowChrome.Apply(main);
            foreach (var (attribute, hr) in WindowChrome.LastResults)
                ctx.Note(string.Create(CultureInfo.InvariantCulture, $"{attribute}: 0x{hr:X8}{(hr < 0 ? " (refused: Windows' own colours stay)" : "")}"));
        });

        ctx.Step("Main window with its title bar", () => ctx.ShootChrome(main, "chrome-main", "Osmium's main window with its title bar and border"));

        ctx.Step("Cold open: the main window's first frame", () =>
        {
            ctx.WaitFor(() => FirstFrames().Count > 0, TimeSpan.FromSeconds(10));
            long ms = FirstFrames()[0];
            ctx.Note($"cold open: first frame {ms} ms after the window process started");
            if (ms > ColdFirstFrameBound.TotalMilliseconds)
                ctx.Problem($"the first frame took {ms} ms (bound {ColdFirstFrameBound.TotalMilliseconds:0} ms)");
        });
    }

    /// <summary>The dialogs, the kit specimen (for the review only), the tray's own shots and the save picker without a
    /// main window.</summary>
    private static void DialogSteps(SelfTestContext ctx)
    {
        var main = ctx.HostMain();

        ctx.Step("About dialog", () =>
        {
            var d = new AboutDialog(ctx.Host);
            _ = d.ShowDialog(main);
            ctx.Pump();
            ctx.Shoot(d, "dialog-about", "About dialog: version, engine fingerprint and licence");
            ctx.ShootChrome(d, "chrome-dialog", "A dialog with its title bar and border");
            d.Close();
            ctx.Pump();
        });

        ctx.Step("A question dialog (review)", () =>
        {
            var d = Ui.BuildMessage(MessageKind.Warning, "Stop the running job and exit?", "Osmium", "Exit", "Keep running");
            _ = d.ShowDialog(main);
            ctx.Pump();
            ctx.ShootForReview(d, "dialog-message-ask");
            d.Close();
            ctx.Pump();
        });

        ctx.Step("Kit specimen (review)", () =>
        {
            foreach (var part in new[] { 1, 2 })
            {
                var w = new Window { Width = 1040, Height = 740, Content = new ScrollViewer { Content = new Specimen(part) }, Title = "Osmium kit" };
                w.Show();
                ctx.Pump();
                ctx.ShootForReview(w, $"kit-specimen-{(part == 1 ? "a" : "b")}");
                w.Close();
                ctx.Pump();
            }
        });

        ctx.Step("Notification-area menu", () => ctx.ShootTray("shoot-tray-menu", "tray-menu",
            ctx.JobId is null ? "Notification-area menu" : "Notification-area menu after the compression job finished"));

        ctx.Step("Notification-area icon frames", () => ctx.ShootTray("shoot-tray-frames", "tray-frames",
            "Notification-area icon: progress from 0 to 100 %, then paused and failed at 50 %"));

        if (!OperatingSystem.IsWindows()) ctx.Skip("Save picker with no main window", "Windows only");
        else
            ctx.Step("Save picker with no main window, cancelled", () =>
            {
                Debug.Assert(OperatingSystem.IsWindows());
                main.CloseDiscarding(); // the pages' edits from earlier steps are not kept
                ctx.Pump();
                var before = Ui.Unattended;
                Ui.Unattended = null;
                bool found = false;
                var canceller = new Thread(() =>
                {
                    Debug.Assert(OperatingSystem.IsWindows());
                    found = Capture.CancelFileDialog(TimeSpan.FromSeconds(20));
                }) { IsBackground = true };
                try
                {
                    canceller.Start();
                    var picked = Ui.PickSaveFileAsync("Save the archive as", "sample.osa", [new FileType("Osmium archive", ["*.osa"])]);
                    ctx.WaitFor(() => picked.IsCompleted, TimeSpan.FromSeconds(30));
                    canceller.Join(TimeSpan.FromSeconds(5));
                    if (!found) ctx.Problem("no file dialog opened");
                    if (picked.Result is not null) ctx.Problem("a cancelled picker returned a path");
                    ctx.Pump();
                    if (OpenWindows().Count > 0) ctx.Problem("a window stays open after the picker: " + string.Join(", ", OpenWindows().Select(w => w.GetType().Name)));
                }
                finally { Ui.Unattended = before; }
                ctx.HostMain();
            });
    }

    /// <summary>Every page at both sizes passes the layout audit (nothing cut, overlapping or outside the window).</summary>
    static partial void LayoutSteps(SelfTestContext ctx)
    {
        var main = ctx.HostMain();
        ctx.Step("Layout of every page at 1040 × 760 and 900 × 600", () =>
        {
            foreach (var (w, h) in new[] { (1040.0, 760.0), (900.0, 600.0) })
            {
                main.Width = w;
                main.Height = h;
                foreach (var page in PageNames.All)
                {
                    main.Navigate(page);
                    ctx.Pump();
                    foreach (var finding in LayoutAudit.Run(main)) ctx.Problem($"{page} at {w}×{h}: {finding}");
                }
            }
            main.Width = MainClient.Width;
            main.Height = MainClient.Height;
            ctx.RestoreMain();
        });
    }

    /// <summary>The two processes' figures: the reopen inside the linger time, handle counts over five cycles, memory,
    /// and the native libraries' paths again after the work.</summary>
    private static void ProcessSteps(SelfTestContext ctx)
    {
        ExactPathStep(ctx, "Native libraries load from the program folder only (after the work)");

        ctx.Step("Reopen inside the linger time", () =>
        {
            int before = FirstFrames().Count;
            ctx.Main.CloseDiscarding();
            ctx.Pump();
            ctx.Host.ShowMain(PageNames.Compress);
            ctx.WaitFor(() => FirstFrames().Count > before, TimeSpan.FromSeconds(10));
            ctx.Note($"reopen: first frame {FirstFrames()[^1]} ms after the request, in the same process ({Environment.ProcessId})");
        });

        if (!OperatingSystem.IsWindows()) ctx.Skip("Handle counts", "Windows only");
        else
            ctx.Step("Handle counts stay flat over five open-and-close cycles", () =>
            {
                Debug.Assert(OperatingSystem.IsWindows());
                Cycle(ctx);
                var start = Capture.Handles();
                for (int i = 0; i < 5; i++) Cycle(ctx);
                var end = Capture.Handles();
                ctx.Note($"window process handles: GDI {start.Gdi} → {end.Gdi}, USER {start.User} → {end.User}");
                if (end.Gdi > start.Gdi + HandleSlack || end.User > start.User + HandleSlack)
                    ctx.Problem($"handles grew over five cycles (GDI {start.Gdi} → {end.Gdi}, USER {start.User} → {end.User})");
            });

        ctx.Step("Memory of both processes", () =>
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            using var me = Process.GetCurrentProcess();
            ctx.Note($"window process: {me.PrivateMemorySize64 / 1048576.0:0.0} MiB private");
            var asked = ctx.Host.RequestAsync(new SelfTestRequest("tray-stats", null));
            ctx.WaitFor(() => asked.IsCompleted, TimeSpan.FromSeconds(30));
            if (asked.IsCompletedSuccessfully && asked.Result is TextReply r) ctx.Note("tray process while the window is open: " + r.Text);
            else ctx.Problem("the tray process did not report its figures");
        });

        ctx.Skip("The linger's end", "this process runs the self-test; the smoke run checks the linger in a normal start");
        ctx.Skip("The window crash rule", "needs a paused job's pending question: the Compress page's steps queue it for the tray");
        ctx.Skip("The not-responding rule", "the switch that stops the heartbeat's answers is not in this build");
    }

    private static void Cycle(SelfTestContext ctx)
    {
        ctx.Main.CloseDiscarding();
        ctx.Pump();
        ctx.HostMain();
        ctx.Pump();
    }

    private static void ExactPathStep(SelfTestContext ctx, string name)
    {
        if (!OperatingSystem.IsWindows()) { ctx.Skip(name, "Windows only"); return; }
        ctx.Step(name, () =>
        {
            Debug.Assert(OperatingSystem.IsWindows());
            foreach (var f in ModuleCheck.CheckThisProcess(trayProcess: false))
                if (f.Error) ctx.Problem(f.ToString());
                else ctx.Note(f.ToString());
        });
    }

    /// <summary>The first-frame times this process logged, in order (ms).</summary>
    private static List<long> FirstFrames() =>
        AppLog.Snapshot().Select(e => FirstFrame().Match(e.Message)).Where(m => m.Success)
            .Select(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();

    [GeneratedRegex(@"^Main window: first frame (\d+) ms")]
    private static partial Regex FirstFrame();

    private static List<Window> OpenWindows() =>
        Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d
            ? d.Windows.Where(w => w.IsVisible).ToList()
            : [];
}
