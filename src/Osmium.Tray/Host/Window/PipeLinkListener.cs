using System.IO.Pipes;
using System.Runtime.Versioning;
using Osmium.Desktop.Link;

namespace Osmium.Tray.Host.Window;

/// <summary>
/// The link's named pipe (current user only, two instances so that a second window is told at once that one runs).
/// Before anything else it checks the connected process: its image must be the program folder's
/// <c>Osmium.Window.exe</c> as a whole path, and its session, integrity level and elevation must equal the tray's. A
/// peer with other rights is told so (its native box explains it); any other refusal just closes the pipe. Both are
/// logged.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PipeLinkListener(string name, LinkMode mode) : ILinkListener
{
    private readonly CancellationTokenSource _stop = new();

    public string Name => name;

    public void Start(Action<LinkPeer> connected) => _ = Task.Run(() => LoopAsync(connected));

    private async Task LoopAsync(Action<LinkPeer> connected)
    {
        var self = PeerRights.Self();
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = LinkClient.CreateServer(name);
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (IOException)
            {
                // Both instances are in use (a window is linked and a second is being refused): try again shortly.
                try { await Task.Delay(200, _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                continue;
            }
            int pid = LinkClient.ClientProcessId(pipe);
            var peer = pid == 0 ? null : PeerRights.Query(pid);
            string? refusal = self is null ? "the tray process could not examine itself" : PeerRights.Check(self, peer, ProgramFiles.Folder, ProgramFiles.Window);
            if (refusal is null)
            {
                connected(new LinkPeer(new StreamLinkTransport(pipe), pid));
                continue;
            }
            AppLog.Error($"A process ({pid}) was refused the link: {refusal}.");
            if (peer?.Image is { } image && ProgramFiles.IsWholePath(image, ProgramFiles.Folder, ProgramFiles.Window))
                _ = TellAsync(pipe, new Welcome(false, mode, LinkRefusal.Rights + ": " + refusal));
            else await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task TellAsync(NamedPipeServerStream pipe, Welcome answer)
    {
        var transport = new StreamLinkTransport(pipe);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            _ = await transport.ReceiveAsync(timeout.Token).ConfigureAwait(false); // its hello
            await transport.SendAsync(answer, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or System.Text.Json.JsonException or InvalidDataException) { }
        finally { await transport.DisposeAsync().ConfigureAwait(false); }
    }

    public void Dispose() => _stop.Cancel();
}
