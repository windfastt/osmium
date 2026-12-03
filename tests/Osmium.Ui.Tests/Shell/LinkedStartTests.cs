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
    public void TheLinkIsMadeBeforeAvaloniaRuns()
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
            object host = hostLink.GetMethod("Connect")!.Invoke(null, [windowEnd, mode])!;
            Assert.True((bool)hostLink.GetProperty("Connected")!.GetValue(host)!);
            Assert.NotNull(hostLink.GetProperty("Settings")!.GetValue(host));
            window.GetType("Osmium.Ui.Shell.MainWindow", throwOnError: true)!.GetProperty("StartOsmium")!.SetValue(null, (Action)(() => { }));
            Assert.NotNull(window.GetType("Osmium.Ui.Host.WindowArgs", throwOnError: true)!.GetMethod("Parse")!
                .Invoke(null, [new[] { "--link", "Osmium.Test.link" }]));
        }
        finally { context.Unload(); }
    }
}
