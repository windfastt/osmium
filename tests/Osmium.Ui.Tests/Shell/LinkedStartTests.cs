using System.Reflection;
using System.Runtime.Loader;

namespace Osmium.Ui.Tests.Shell;

/// <summary>
/// The window process links to the tray before Avalonia starts, so nothing on that path may need Avalonia's services.
/// The headless session of this test assembly has them all, so the check loads the window's assemblies afresh in a
/// context of their own, where no Avalonia app was ever built, and makes the link there.
/// </summary>
public class LinkedStartTests
{
    /// <summary>Loads Osmium's and Avalonia's assemblies from the test's folder into this context, everything else from
    /// the default one.</summary>
    private sealed class Bare() : AssemblyLoadContext("without Avalonia running", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            string path = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
            bool ours = name.Name is { } n && (n.StartsWith("Osmium", StringComparison.Ordinal) || n.StartsWith("Avalonia", StringComparison.Ordinal)
                || n.StartsWith("MicroCom", StringComparison.Ordinal));
            return ours && File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }

    [Fact]
    public async Task TheLinkIsMadeBeforeAvaloniaRuns()
    {
        var context = new Bare();
        try
        {
            var window = context.LoadFromAssemblyName(new AssemblyName("Osmium.Window"));
            var desktop = context.LoadFromAssemblyName(new AssemblyName("Osmium.Desktop"));
            Assert.NotSame(typeof(Osmium.Ui.Host.HostLink).Assembly, window);

            var pair = desktop.GetType("Osmium.Desktop.Link.InMemoryLinkTransport", throwOnError: true)!
                .GetMethod("CreatePair")!.Invoke(null, null)!;
            object windowEnd = pair.GetType().GetField("Item2")!.GetValue(pair)!;
            var mode = Enum.ToObject(desktop.GetType("Osmium.Desktop.Link.LinkMode", throwOnError: true)!, 0);
            var hostLink = window.GetType("Osmium.Ui.Host.HostLink", throwOnError: true)!;

            // What RunLinked does before it builds the Avalonia app.
            object host = hostLink.GetMethod("ConnectBeforeUi")!.Invoke(null, [windowEnd, mode])!;
            Assert.True((bool)hostLink.GetProperty("Connected")!.GetValue(host)!);

            // The tray's first messages arrive before the app is set up: they wait, and nothing creates the dispatcher
            // (which would make the link's reader thread the UI thread and the app's setup fail).
            object trayEnd = pair.GetType().GetField("Item1")!.GetValue(pair)!;
            var send = trayEnd.GetType().GetMethod("SendAsync")!;
            foreach (var kind in new[] { "Osmium.Desktop.Link.StateComplete", "Osmium.Desktop.Link.Heartbeat", "Osmium.Desktop.Link.UnsavedPagesRequest" })
                await (Task)send.Invoke(trayEnd, [Activator.CreateInstance(desktop.GetType(kind, throwOnError: true)!)!, CancellationToken.None])!;
            var waiting = hostLink.GetProperty("Waiting", BindingFlags.NonPublic | BindingFlags.Instance)!;
            for (int i = 0; i < 200 && (int)waiting.GetValue(host)! < 3; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(3, (int)waiting.GetValue(host)!);
            var dispatcher = context.LoadFromAssemblyName(new AssemblyName("Avalonia.Base")).GetType("Avalonia.Threading.Dispatcher", throwOnError: true)!;
            Assert.Null(dispatcher.GetField("s_uiThread", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
            Assert.NotNull(hostLink.GetProperty("Settings")!.GetValue(host));
            window.GetType("Osmium.Ui.Shell.MainWindow", throwOnError: true)!.GetProperty("StartOsmium")!.SetValue(null, (Action)(() => { }));
            Assert.NotNull(window.GetType("Osmium.Ui.Host.WindowArgs", throwOnError: true)!.GetMethod("Parse")!
                .Invoke(null, [new[] { "--link", "Osmium.Test.link" }]));
        }
        finally { context.Unload(); }
    }

    [Fact]
    public Task WhatArrivedBeforeTheUiIsHandledInOrderOnceItRuns() => Headless.Run(async () =>
    {
        var (tray, window) = Osmium.Desktop.Link.InMemoryLinkTransport.CreatePair();
        var host = Osmium.Ui.Host.HostLink.ConnectBeforeUi(window);
        await tray.SendAsync(new Osmium.Desktop.Link.StatusLine(["first"]) { Id = 1 });
        await tray.SendAsync(new Osmium.Desktop.Link.StatusLine(["second"]) { Id = 2 });
        for (int i = 0; i < 200 && host.Waiting < 2; i++) await Task.Delay(10);
        Assert.Equal(2, host.Waiting);
        Assert.Equal(["Idle"], host.Status);
        host.UiReady();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, host.Waiting);
        Assert.Equal(["second"], host.Status);
        await tray.SendAsync(new Osmium.Desktop.Link.StatusLine(["third"]) { Id = 3 });
        for (int i = 0; i < 200 && host.Status[0] != "third"; i++) { await Task.Delay(10); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
        Assert.Equal(["third"], host.Status);
    });
}
