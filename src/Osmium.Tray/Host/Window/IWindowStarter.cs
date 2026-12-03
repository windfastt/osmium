using Osmium.Desktop.Link;

namespace Osmium.Tray.Host.Window;

/// <summary>A window process the tray holds: its id, its end, and a way to end it.</summary>
public interface IWindowProcess : IDisposable
{
    int Id { get; }

    /// <summary>Completes when the process has ended.</summary>
    Task Exited { get; }

    /// <summary>Ends the process at once (<c>TerminateProcess</c> on the kept handle).</summary>
    void Terminate();
}

/// <summary>
/// Starts the window process and hands it the foreground. The Windows implementation starts only the program folder's
/// <c>Osmium.Window.exe</c>, by whole path, with the checked file held open until <c>CreateProcessW</c> returned
/// (<see cref="ProgramFiles.OpenChecked"/>); tests start a fake window over an in-memory link.
/// </summary>
public interface IWindowStarter
{
    /// <summary>Starts the window process with <c>--link &lt;name&gt;</c> (and the self-test switch in that mode);
    /// null when it could not be started (logged with the reason).</summary>
    IWindowProcess? Start(string linkName, LinkMode mode);

    /// <summary>A window process the tray did not start (adopted only when the tray has no child), or null.</summary>
    IWindowProcess? Attach(int processId);

    /// <summary><c>AllowSetForegroundWindow</c>: lets the window process take the foreground for what it shows next.</summary>
    void AllowForeground(int processId);
}

/// <summary>A window process connected on the link and checked (image and rights), not yet greeted.</summary>
public sealed record LinkPeer(ILinkTransport Transport, int ProcessId);

/// <summary>
/// The link's server: it listens from the tray's start (so the window process started next, or one that outlived a
/// tray crash, finds it) and reports each connection whose peer passed the checks. Connections arrive on any thread.
/// </summary>
public interface ILinkListener : IDisposable
{
    /// <summary>The pipe's name, passed to the window process as <c>--link</c>.</summary>
    string Name { get; }

    /// <summary>Starts listening; <paramref name="connected"/> is called for each checked connection.</summary>
    void Start(Action<LinkPeer> connected);
}
