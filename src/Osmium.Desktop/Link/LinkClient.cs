using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Osmium.Desktop.Link;

/// <summary>How a window process's attempt to link with the tray process ended.</summary>
public enum LinkOutcome
{
    /// <summary>Linked: the transport is ready and the tray's state follows.</summary>
    Connected,
    /// <summary>No tray process answered (none runs, or it did not answer in time).</summary>
    NoTray,
    /// <summary>Another window process is linked: forward <c>show</c> and exit.</summary>
    Busy,
    /// <summary>The peer or its answer was refused; <see cref="LinkConnection.UserText"/> says so when the user can act.</summary>
    Refused,
}

/// <param name="Mode">The tray's mode: the window honours its self-test switches only when it is self-test.</param>
/// <param name="Reason">Why the link was refused, for the log.</param>
/// <param name="UserText">What the window process says in its native box, when there is something the user can do.</param>
public sealed record LinkConnection(LinkOutcome Outcome, ILinkTransport? Transport, LinkMode Mode, string? Reason, string? UserText);

/// <summary>The reasons a tray process refuses a window in its <see cref="Welcome"/>, first word of the reason.</summary>
public static class LinkRefusal
{
    public const string Version = "version", Mode = "mode", Rights = "rights";

    /// <summary>What the window says for a refusal (null: nothing the user can do; it is logged).</summary>
    public static string? UserText(string? reason) =>
        reason is null ? null
        : reason.StartsWith(Version, StringComparison.Ordinal) ? PeerRights.Mismatch
        : reason.StartsWith(Rights, StringComparison.Ordinal) ? PeerRights.DifferentRights
        : null;
}

/// <summary>The window process's end of the link: connecting, checking the tray process and the handshake.</summary>
public static partial class LinkClient
{
    /// <summary>This build's version: both executables ship together, so any difference refuses the link.</summary>
    public static string Build { get; } =
        typeof(LinkProtocol).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(LinkProtocol).Assembly.GetName().Version?.ToString() ?? "0";

    /// <summary>The tray's answer to the handshake must come within this time.</summary>
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Says hello on a checked transport and reads the tray's answer.</summary>
    public static async Task<LinkConnection> HandshakeAsync(ILinkTransport transport, LinkMode mode, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HandshakeTimeout);
        LinkMessage? answer;
        try
        {
            await transport.SendAsync(new Hello(LinkProtocol.Version, Build, mode, Environment.ProcessId) { Id = 1 }, timeout.Token);
            answer = await transport.ReceiveAsync(timeout.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.Text.Json.JsonException or InvalidDataException)
        {
            await transport.DisposeAsync();
            return new LinkConnection(LinkOutcome.NoTray, null, mode, "the tray process did not answer the handshake: " + e.Message, null);
        }
        switch (answer)
        {
            case Welcome { Accepted: true } w:
                return new LinkConnection(LinkOutcome.Connected, transport, w.Mode, null, null);
            case Welcome w:
                await transport.DisposeAsync();
                return new LinkConnection(LinkOutcome.Refused, null, mode, w.Reason, LinkRefusal.UserText(w.Reason));
            case Busy:
                await transport.DisposeAsync();
                return new LinkConnection(LinkOutcome.Busy, null, mode, "another window process is linked", null);
            default:
                await transport.DisposeAsync();
                return new LinkConnection(LinkOutcome.NoTray, null, mode, "the tray process closed the link", null);
        }
    }

    /// <summary>
    /// Connects to the tray process on <paramref name="pipeName"/> within <paramref name="timeout"/>, checks that the
    /// server is the program folder's <c>Osmium.App.exe</c> with this process's rights, then shakes hands.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static async Task<LinkConnection> ConnectAsync(string pipeName, LinkMode mode, TimeSpan timeout, CancellationToken ct = default)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(timeout, ct); }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            await pipe.DisposeAsync();
            return new LinkConnection(LinkOutcome.NoTray, null, mode, "no tray process answered: " + e.Message, null);
        }
        string? refusal = GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server)
            ? PeerRights.Check(PeerRights.Self()!, PeerRights.Query((int)server), ProgramFiles.Folder, ProgramFiles.Tray)
            : "the tray process's id could not be read";
        if (refusal is not null)
        {
            await pipe.DisposeAsync();
            AppLog.Error("The link to the tray process was refused: " + refusal);
            return new LinkConnection(LinkOutcome.Refused, null, mode, refusal,
                refusal.Contains("program folder", StringComparison.Ordinal) ? null : PeerRights.DifferentRights);
        }
        return await HandshakeAsync(new StreamLinkTransport(pipe), mode, ct);
    }

    /// <summary>The pipe the tray process serves the link on: two instances, so a second window gets an immediate
    /// "busy" after the checks instead of waiting out a timeout; the current user only.</summary>
    [SupportedOSPlatform("windows")]
    public static NamedPipeServerStream CreateServer(string pipeName) =>
        new(pipeName, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>The connected client's process id (the tray checks it before anything else), or 0.</summary>
    [SupportedOSPlatform("windows")]
    public static int ClientProcessId(NamedPipeServerStream pipe) =>
        GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint id) ? (int)id : 0;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
}
