using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;

namespace Osmium.Desktop.Link;

/// <summary>One end of the link: sends and receives whole messages in order. Implementations: the pipe
/// (<see cref="StreamLinkTransport"/> over a connected, peer-checked pipe) and <see cref="InMemoryLinkTransport"/>
/// for tests, which connects a real tray host to a window host inside one process.</summary>
public interface ILinkTransport : IAsyncDisposable
{
    /// <summary>Sends <paramref name="message"/>. A message over <see cref="LinkProtocol.MaxMessage"/> is not sent: it
    /// throws <see cref="LinkMessageTooLargeException"/> (a bug in the sender), and the link stays up.</summary>
    Task SendAsync(LinkMessage message, CancellationToken ct = default);

    /// <summary>The next message, or null when the other end closed the link.</summary>
    Task<LinkMessage?> ReceiveAsync(CancellationToken ct = default);
}

/// <summary>A message larger than <see cref="LinkProtocol.MaxMessage"/>, refused before it was sent or allocated.</summary>
public sealed class LinkMessageTooLargeException(string kind, long bytes)
    : IOException($"A link message ({kind}, {bytes:N0} bytes) is larger than the limit.")
{
    public string Kind { get; } = kind;
    public long Bytes { get; } = bytes;
}

/// <summary>Encoding of link messages and the descriptions logs may carry.</summary>
public static class LinkCodec
{
    /// <summary>The message as UTF-8 JSON, checked against the size limit.</summary>
    public static byte[] Encode(LinkMessage message)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message, LinkJson.Default.LinkMessage);
        if (body.Length > LinkProtocol.MaxMessage) throw new LinkMessageTooLargeException(KindOf(message), body.Length);
        return body;
    }

    /// <summary>The message from its UTF-8 JSON; an unknown kind or a malformed body throws <see cref="JsonException"/>.</summary>
    public static LinkMessage Decode(ReadOnlySpan<byte> body) =>
        JsonSerializer.Deserialize(body, LinkJson.Default.LinkMessage) ?? throw new JsonException("Empty link message.");

    /// <summary>The message's kind, as it appears on the wire ("ask", "password-answer").</summary>
    public static string KindOf(LinkMessage message) =>
        message.GetType().Name;

    /// <summary>Whether the message's kind can carry a secret (<see cref="LinkSecretAttribute"/>).</summary>
    public static bool IsSecret(LinkMessage message) =>
        message.GetType().GetCustomAttribute<LinkSecretAttribute>() is not null;

    /// <summary>What a log line or an exception text may say about a message: its kind and length only.</summary>
    public static string Describe(LinkMessage message, int length) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{KindOf(message)} ({length:N0} bytes)");
}

/// <summary>
/// The link's framing over a connected stream: a 4-byte little-endian length, then that many bytes of JSON. The length
/// is checked against <see cref="LinkProtocol.MaxMessage"/> before anything is allocated. The pipe's peer and rights
/// checks happen before a stream is handed to this class.
/// </summary>
public sealed class StreamLinkTransport(Stream stream) : ILinkTransport
{
    private readonly SemaphoreSlim _send = new(1, 1);

    public async Task SendAsync(LinkMessage message, CancellationToken ct = default)
    {
        byte[] body = LinkCodec.Encode(message);
        var len = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, body.Length);
        await _send.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(len, ct);
            await stream.WriteAsync(body, ct);
            await stream.FlushAsync(ct);
        }
        finally { _send.Release(); }
    }

    public async Task<LinkMessage?> ReceiveAsync(CancellationToken ct = default)
    {
        var len = new byte[4];
        try { await stream.ReadExactlyAsync(len, ct); }
        catch (EndOfStreamException) { return null; }
        int n = BinaryPrimitives.ReadInt32LittleEndian(len);
        if (n <= 0 || n > LinkProtocol.MaxMessage) throw new InvalidDataException("Invalid link message length.");
        var body = new byte[n];
        await stream.ReadExactlyAsync(body, ct);
        return LinkCodec.Decode(body);
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}

/// <summary>Two connected ends in one process. Every message is encoded and decoded as on the pipe, so the size limit
/// and the JSON metadata are exercised.</summary>
public sealed class InMemoryLinkTransport : ILinkTransport
{
    private readonly Channel<byte[]> _in, _out;

    private InMemoryLinkTransport(Channel<byte[]> @in, Channel<byte[]> @out) { _in = @in; _out = @out; }

    /// <summary>A connected pair: what one end sends, the other receives.</summary>
    public static (InMemoryLinkTransport Tray, InMemoryLinkTransport Window) CreatePair()
    {
        var a = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        var b = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        return (new InMemoryLinkTransport(a, b), new InMemoryLinkTransport(b, a));
    }

    public async Task SendAsync(LinkMessage message, CancellationToken ct = default) => await _out.Writer.WriteAsync(LinkCodec.Encode(message), ct);

    public async Task<LinkMessage?> ReceiveAsync(CancellationToken ct = default)
    {
        try { return LinkCodec.Decode(await _in.Reader.ReadAsync(ct)); }
        catch (ChannelClosedException) { return null; }
    }

    public ValueTask DisposeAsync()
    {
        _out.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
