namespace Osmium.Ui.Host;

/// <summary>
/// The window process's command line. The tray process starts it with <c>--link &lt;name&gt;</c> (and
/// <c>--selftest-window --selftest-out &lt;dir&gt; [--selftest-dark]</c> in a self-test run, honoured only when the tray's
/// handshake says self-test). Started any
/// other way (a pinned taskbar button, a stray shortcut) it has no link name: it looks for the tray process on the
/// user's link for at most 2 s, and otherwise starts <c>Osmium.App.exe</c> and exits. <c>--smoke-alone [log]</c> and
/// <c>--selftest-aot-parity</c> open no link.
/// </summary>
public sealed record WindowArgs(string? Link, bool SelfTest, bool SmokeAlone, string? SmokeLog)
{
    /// <summary>Where a self-test run writes its shots, log and manifest; null outside one.</summary>
    public string? SelfTestOut { get; init; }

    /// <summary>The self-test run is the dark one.</summary>
    public bool SelfTestDark { get; init; }

    /// <summary>The accessibility probe's page (<c>shell</c>: the shell and the kit); null for a self-test run.</summary>
    public string? SelfTestProbe { get; init; }

    public static WindowArgs Parse(IReadOnlyList<string> args)
    {
        string? link = null, smokeLog = null, selfTestOut = null, probe = null;
        bool selfTest = false, smoke = false, dark = false;
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--link" when i + 1 < args.Count: link = args[++i]; break;
                case "--selftest-window": selfTest = true; break;
                case "--selftest-out" when i + 1 < args.Count: selfTestOut = args[++i]; break;
                case "--selftest-dark": dark = true; break;
                case "--selftest-probe" when i + 1 < args.Count: probe = args[++i]; break;
                case "--smoke-alone":
                    smoke = true;
                    if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) smokeLog = args[++i];
                    break;
            }
        }
        // A link name is a pipe name: letters, digits, dots and dashes only (it never carries a path or a secret).
        if (link is not null && (link.Length is 0 or > 200 || !link.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))) link = null;
        return new WindowArgs(link, selfTest, smoke, smokeLog) { SelfTestOut = selfTest ? selfTestOut : null, SelfTestDark = selfTest && dark, SelfTestProbe = selfTest ? probe : null };
    }
}
