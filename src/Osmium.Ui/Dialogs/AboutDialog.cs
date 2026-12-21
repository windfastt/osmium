using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Osmium.Desktop;
using Osmium.Ui.Controls;
using Osmium.Ui.Host;

namespace Osmium.Ui.Dialogs;

/// <summary>
/// Version, engine fingerprint and licence: the 64-DIP app icon beside "Osmium" in Title, a spec line with the version
/// and the engine's fingerprint, the licence in one line (MITNC-1.0 and what it means), the project's link, and the
/// licence files shipped in the program folder (opened with the program Windows uses for them). <b>Copy</b> copies
/// "Osmium &lt;version&gt; (engine &lt;fingerprint&gt;)". Close is the default.
/// </summary>
[LayoutStrict]
public sealed class AboutDialog : ThemedDialog
{
    public const string ProjectUrl = "https://github.com/windfastt/osmium";

    /// <summary>The license in one line: its name, whom it covers, and that Osmium comes without warranty.</summary>
    public const string LicenseText =
        "MITNC-1.0 (MIT terms for everyone except Anthropic, PBC and its affiliates) — provided as is, without warranty of any kind.";

    private readonly TextBlock _spec;

    public AboutDialog(HostLink host)
    {
        Title = "About Osmium";
        var asm = typeof(AboutDialog).Assembly;
        Version = AboutInfo.DisplayVersion(asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0");
        string? copyright = asm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright;

        var icon = new Image { Width = 64, Height = 64, VerticalAlignment = VerticalAlignment.Top };
        using (var s = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Osmium.Window/Assets/osmium.ico")))
            icon.Source = Bitmap.DecodeToWidth(s, 128);
        AutomationName(icon, "Osmium");
        _spec = new TextBlock { Classes = { "spec" }, Text = SpecLine(null) };
        var title = new TextBlock { Text = "Osmium", Classes = { "title" } };
        var heading = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { _spec, title } };
        var lines = new StackPanel { Spacing = 6, MaxWidth = 440 };
        if (copyright is not null) lines.Children.Add(new TextBlock { Text = copyright, Classes = { "caption" } });
        lines.Children.Add(new TextBlock { Text = LicenseText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        var link = new Button { Content = ProjectUrl, Classes = { "flat", "link" }, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0) };
        link.Click += (_, _) => ShellOpen.Open(ProjectUrl);
        lines.Children.Add(link);
        Body = new StackPanel
        {
            Spacing = 16,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { icon, heading } },
                lines,
            },
        };

        AddButton("Copy", () => _ = CopyAsync());
        AddButton("License", () => OpenNotice("LICENSE.txt"));
        AddButton("Third-party notices", () => OpenNotice("THIRD-PARTY-NOTICES.txt"));
        AddButton("Close", Close, isDefault: true, isCancel: true, primary: true);
        _ = LoadFingerprintAsync(host);
    }

    /// <summary>The version shown ("0.2.0 (commit 1a2b3c4)").</summary>
    public string Version { get; }

    /// <summary>The engine fingerprint, once the tray process answered (null before).</summary>
    public string? Fingerprint { get; private set; }

    /// <summary>What Copy puts on the clipboard.</summary>
    public string CopyText => $"Osmium {Version} (engine {Fingerprint ?? "unknown"})";

    private string SpecLine(string? fingerprint) =>
        $"VERSION {Version.ToUpperInvariant()} · ENGINE {fingerprint ?? "…"}";

    private async Task LoadFingerprintAsync(HostLink host)
    {
        try { Fingerprint = await host.EngineFingerprintAsync(); }
        catch (HostUnavailableException) { Fingerprint = AboutInfo.EngineFingerprint(); }
        _spec.Text = SpecLine(Fingerprint);
    }

    private async Task CopyAsync()
    {
        if (Clipboard is { } clipboard) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, CopyText);
    }

    /// <summary>Opens a licence file from the program folder with the program Windows uses for it.</summary>
    private static void OpenNotice(string file)
    {
        string path = Path.Combine(AppContext.BaseDirectory, file);
        if (!File.Exists(path))
        {
            _ = Ui.InfoAsync($"{file} is not in the program folder ({AppContext.BaseDirectory}). It is published with Osmium's source code at {ProjectUrl}.");
            return;
        }
        ShellOpen.Open(path);
    }

    private static void AutomationName(Control c, string name) => Avalonia.Automation.AutomationProperties.SetName(c, name);
}
