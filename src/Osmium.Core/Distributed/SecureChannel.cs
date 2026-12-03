using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Distributed;

/// <summary>
/// Cluster pairing key: 32 random bytes shown as <c>OSM1-XXXXX-…</c> (base32). Passphrase-derived keys are
/// deliberately not supported: a LAN eavesdropper could brute-force them offline from the handshake.
/// </summary>
public sealed class ClusterKey : IDisposable
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no I, O, 0, 1
    private const string Prefix = "OSM1";
    /// <summary>32 key bytes + 2 checksum bytes = 272 bits = 55 base32 characters (the last one has 3 zero bits).</summary>
    private const int BodyLength = 55;
    // Pinned, so that the garbage collector leaves no copies behind; zeroed by Dispose.
    private readonly byte[] _master = GC.AllocateArray<byte>(32, pinned: true);
    private readonly byte[] _discovery = GC.AllocateArray<byte>(32, pinned: true);
    private readonly byte[] _tag = GC.AllocateArray<byte>(8, pinned: true);
    private bool _disposed;

    internal ReadOnlySpan<byte> Master => Live(_master);
    internal ReadOnlySpan<byte> DiscoveryKey => Live(_discovery);
    /// <summary>The cluster identifier sent in clear in discovery probes and hellos.</summary>
    internal ReadOnlySpan<byte> Tag => Live(_tag);

    private ReadOnlySpan<byte> Live(byte[] b)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return b;
    }

    private ClusterKey(ReadOnlySpan<byte> master)
    {
        master.CopyTo(_master);
        HKDF.Expand(HashAlgorithmName.SHA256, _master, _discovery, "osmium/cluster/disc/v1"u8);
        Span<byte> tag = stackalloc byte[32];
        HMACSHA256.HashData(_master, "osmium/cluster-id"u8, tag);
        tag[..8].CopyTo(_tag);
        CryptographicOperations.ZeroMemory(tag);
    }

    public static ClusterKey Generate()
    {
        Span<byte> master = stackalloc byte[32];
        RandomNumberGenerator.Fill(master);
        var key = new ClusterKey(master);
        CryptographicOperations.ZeroMemory(master);
        return key;
    }

    /// <summary>Zeroes the key material; the key cannot be used afterwards.</summary>
    public void Dispose()
    {
        _disposed = true;
        CryptographicOperations.ZeroMemory(_master);
        CryptographicOperations.ZeroMemory(_discovery);
        CryptographicOperations.ZeroMemory(_tag);
    }

    /// <summary>
    /// Parses a key the way people paste it: letter case, spaces, line breaks, every kind of dash and invisible
    /// characters (zero-width spaces, byte-order marks, soft hyphens, direction marks) are ignored. Errors are
    /// <see cref="FormatException"/>s with a message that can be shown to the user as is.
    /// </summary>
    public static ClusterKey Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string s = Normalize(text);
        if (s.Length == 0) throw new FormatException("The cluster key is empty.");
        if (!s.StartsWith(Prefix, StringComparison.Ordinal))
            throw new FormatException("This is not an Osmium cluster key: cluster keys start with OSM1-.");
        // The prefix contains '1', so the check for excluded characters starts after it.
        string body = s[Prefix.Length..];
        foreach (char c in body)
        {
            if (Alphabet.Contains(c)) continue;
            if (c is 'I' or 'O' or '0' or '1')
                throw new FormatException($"The cluster key contains '{c}', which cluster keys never use (they have no I, O, 0 or 1). Check the key for a typo.");
            throw new FormatException($"The cluster key contains '{c}' (U+{(int)c:X4}), which is not a cluster key character.");
        }
        if (body.Length < BodyLength)
            throw new FormatException($"The cluster key is too short: {body.Length} of {BodyLength} characters after OSM1-. Copy the whole key.");

        var bytes = new byte[34];
        int buffer = 0, bits = 0, n = 0;
        foreach (char c in body.AsSpan(0, BodyLength))
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(c);
            bits += 5;
            if (bits >= 8) { bytes[n++] = (byte)(buffer >> (bits - 8)); bits -= 8; }
            buffer &= (1 << bits) - 1;
        }
        var master = bytes.AsSpan(0, 32);
        bool checksumOk = SHA256.HashData(master).AsSpan(0, 2).SequenceEqual(bytes.AsSpan(32, 2));
        // Version 0.1.1 ignored extra trailing characters and the 3 pad bits, so a saved key that has either keeps
        // working when its first 34 bytes verify (it derives the same master key); anything that does not verify is a typo.
        if (body.Length > BodyLength && !checksumOk)
            throw new FormatException($"The cluster key is too long: {body.Length} of {BodyLength} characters after OSM1-.");
        try
        {
            if (!checksumOk)
                throw new FormatException("The cluster key does not match its checksum. Check it for a typo, or copy it again.");
            return new ClusterKey(master);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>Upper-cases and drops everything that is not part of the key text itself.</summary>
    private static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            if (!IsIgnorable(c)) sb.Append(char.ToUpperInvariant(c));
        return sb.ToString();
    }

    /// <summary>
    /// Whitespace (including line breaks and no-break spaces), control characters, dashes (U+002D, U+2010–U+2015,
    /// U+2212 minus, U+00AD soft hyphen, U+FE63, U+FF0D and any other dash punctuation) and invisible format
    /// characters (U+200B–U+200D, U+2060 word joiner, U+FEFF byte-order mark, direction marks).
    /// </summary>
    private static bool IsIgnorable(char c)
    {
        if (char.IsWhiteSpace(c) || char.IsControl(c)) return true;
        if (c is '-' or '\u2212' or '\u00AD' or '\uFE63' or '\uFF0D' or (>= '\u2010' and <= '\u2015')) return true;
        if (c is (>= '\u200B' and <= '\u200D') or '\u2060' or '\uFEFF') return true;
        var cat = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c);
        return cat is System.Globalization.UnicodeCategory.DashPunctuation or System.Globalization.UnicodeCategory.Format;
    }

    public override string ToString()
    {
        var data = new byte[34];
        Master.CopyTo(data);
        SHA256.HashData(Master).AsSpan(0, 2).CopyTo(data.AsSpan(32));
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        CryptographicOperations.ZeroMemory(data);
        var groups = Enumerable.Range(0, (sb.Length + 4) / 5).Select(i => sb.ToString(i * 5, Math.Min(5, sb.Length - i * 5)));
        return "OSM1-" + string.Join('-', groups);
    }
}

public static class Protocol
{
    /// <summary>Cluster protocol version. Version 2 frames the handshake transcript, confirms keys from the cluster
    /// key and the shared secret, and sends capabilities only after authentication; peers of version 1 are refused.</summary>
    public const ushort Version = 2;
    public const int DefaultPort = 46510;
    public const int DiscoveryPort = 46511;
    public const int MaxFrame = (1 << 20) + 1024;
    public const int Chunk = 1 << 20;

    public const byte Caps = 0x10, Heartbeat = 0x11, Reject = 0x12;
    public const byte TaskBegin = 0x20, TaskData = 0x21, TaskEnd = 0x22, TaskCancel = 0x23;
    public const byte ResultBegin = 0x30, ResultData = 0x31, ResultEnd = 0x32;
    public const byte Bye = 0x41;

    public const byte KindTrials = 1, KindCompress = 2;

    /// <summary>Identifies the exact engine build and its active encoder generation: workers with a different
    /// fingerprint are refused, because version skew (or encoders writing other bytes, which makes trial sizes differ)
    /// would make honest workers fail verification. Reading it decides the encoder generation if nothing has yet.</summary>
    public static byte[] EngineFingerprint() => EngineFingerprint(Codecs.Native.EncoderGeneration.Active.Id);

    internal static byte[] EngineFingerprint(string encoderGeneration)
    {
        var sb = new StringBuilder($"osa{Container.Osa.Major}.{Container.Osa.Minor};");
        foreach (var m in MethodRegistry.Default.All)
        {
            sb.Append(m.Id).Append(':').Append(m.Name).Append('(');
            foreach (var p in m.Params) sb.Append(p.Name).Append('=').Append(p.Default).Append(',');
            sb.Append(");");
        }
        sb.Append(typeof(Protocol).Assembly.GetName().Version);
        sb.Append(";enc=").Append(encoderGeneration);
        return SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))[..16];
    }
}

/// <summary>
/// Authenticated, encrypted, framed duplex channel (cluster protocol 2).
/// Handshake, in plain length-prefixed frames: Hello(version, fingerprint, nonce, ephemeral P-256 key, cluster tag) from
/// the coordinator, the same from the worker as its Challenge; both are read exactly (nothing may follow, the key must
/// be an uncompressed P-256 key). TH = SHA-256("osmium/cluster/v2/transcript" ‖ len ‖ Hello ‖ len ‖ Challenge).
/// PRK = HKDF-Extract(salt TH, K_master ‖ ECDH secret) gives the session keys and two confirmation keys, so
/// Auth = HMAC(K_c, "c-auth" ‖ TH) and AuthOk = HMAC(K_s, "s-auth" ‖ TH) prove both the cluster key and the shared
/// secret. Only then, encrypted, each side sends its capabilities (name, slots, memory), which are clamped.
/// Frames: one AES-256-GCM key + IV per direction, nonce = IV ⊕ seq; the strict per-direction sequence rejects
/// replayed or reordered frames. A peer of another protocol version is refused by version, never downgraded.
/// </summary>
public sealed class SecureChannel : IAsyncDisposable
{
    /// <summary>Slots and memory a peer can claim; larger claims are clamped.</summary>
    public const int MaxPeerSlots = 4096;
    public const long MaxPeerMemory = 1L << 44;

    /// <summary>Length of an uncompressed P-256 public key in SubjectPublicKeyInfo form, and its fixed beginning
    /// (SEQUENCE, id-ecPublicKey, prime256v1, BIT STRING, uncompressed point).</summary>
    private const int P256SpkiLength = 91;
    private static ReadOnlySpan<byte> P256SpkiPrefix =>
    [
        0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x02, 0x01, 0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE,
        0x3D, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00, 0x04,
    ];

    private readonly Stream _s;
    private readonly AesGcm _send, _recv;
    private readonly byte[] _sendIv, _recvIv;
    private ulong _sendSeq, _recvSeq;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private volatile bool _broken;

    /// <summary>How long writing one frame may take; a peer that stops reading breaks the channel after it.</summary>
    public TimeSpan WriteTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long <see cref="ReceiveAsync"/> waits for a frame; infinite unless set. Both sides send a heartbeat
    /// every 2 s, so a peer that sends nothing for this long is gone or stuck.</summary>
    public TimeSpan IdleTimeout { get; set; } = Timeout.InfiniteTimeSpan;

    public string PeerName { get; private set; } = "";
    public int PeerSlots { get; private set; }
    public long PeerMemory { get; private set; }

    private SecureChannel(Stream s, ReadOnlySpan<byte> kSend, byte[] ivSend, ReadOnlySpan<byte> kRecv, byte[] ivRecv)
    {
        _s = s;
        _send = new AesGcm(kSend, 16);
        _recv = new AesGcm(kRecv, 16);
        _sendIv = ivSend;
        _recvIv = ivRecv;
    }

    // ------------------------------------------------------------------ plaintext handshake framing

    private static async Task WritePlainAsync(Stream s, byte[] payload, CancellationToken ct)
    {
        var len = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, payload.Length);
        await s.WriteAsync(len, ct);
        await s.WriteAsync(payload, ct);
        await s.FlushAsync(ct);
    }

    private static async Task<byte[]> ReadPlainAsync(Stream s, CancellationToken ct)
    {
        var len = new byte[4];
        await s.ReadExactlyAsync(len, ct);
        int n = BinaryPrimitives.ReadInt32LittleEndian(len);
        if (n is < 1 or > 65536) throw new InvalidDataException("Invalid handshake frame.");
        var b = new byte[n];
        await s.ReadExactlyAsync(b, ct);
        return b;
    }

    private static byte[] HelloBytes(byte[] pub, ReadOnlySpan<byte> tag) =>
        new IO.BlobWriter().Raw("OSM1"u8).U(Protocol.Version).Raw(Protocol.EngineFingerprint()).Raw(RandomNumberGenerator.GetBytes(32))
            .Bytes(pub).Raw(tag).ToArray();

    private sealed record Hello(byte[] Fingerprint, byte[] Pub, byte[] Tag);

    /// <summary>The protocol version a hello declares, or null when it is not an Osmium hello at all.</summary>
    private static int? VersionOf(byte[] b)
    {
        try
        {
            var r = new IO.BlobReader(b);
            if (!r.Raw(4).SequenceEqual("OSM1"u8)) return null;
            return r.Int(65535);
        }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>Reads a hello of this protocol version exactly: every field, nothing after them, a P-256 key.</summary>
    private static Hello ParseHello(byte[] b)
    {
        var r = new IO.BlobReader(b);
        if (!r.Raw(4).SequenceEqual("OSM1"u8)) throw new InvalidDataException("Not an Osmium peer.");
        if (r.Int(65535) != Protocol.Version) throw new InvalidDataException("Wrong protocol version.");
        var fingerprint = r.Raw(16).ToArray();
        r.Raw(32); // nonce: part of the transcript
        var pub = r.Bytes(P256SpkiLength).ToArray();
        var tag = r.Raw(8).ToArray();
        if (!r.End) throw new InvalidDataException("Unexpected bytes after the handshake message.");
        if (pub.Length != P256SpkiLength) throw new InvalidDataException("The peer's key is not a P-256 key.");
        return new Hello(fingerprint, pub, tag);
    }

    /// <summary>The transcript hash: domain-separated, each message with its length.</summary>
    private static byte[] Transcript(byte[] hello, byte[] challenge)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData("osmium/cluster/v2/transcript"u8);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, hello.Length);
        h.AppendData(len);
        h.AppendData(hello);
        BinaryPrimitives.WriteInt32LittleEndian(len, challenge.Length);
        h.AppendData(len);
        h.AppendData(challenge);
        return h.GetHashAndReset();
    }

    /// <summary>Session and confirmation keys from the cluster key, the ECDH secret and the transcript.</summary>
    private sealed class Keys : IDisposable
    {
        private readonly byte[] _okm;
        public ReadOnlySpan<byte> C2S => _okm.AsSpan(0, 32);
        public ReadOnlySpan<byte> S2C => _okm.AsSpan(32, 32);
        public byte[] IvC2S => _okm[64..76];
        public byte[] IvS2C => _okm[76..88];
        public byte[] AuthC { get; }
        public byte[] AuthS { get; }

        public Keys(ClusterKey key, ECDiffieHellman mine, byte[] peerPub, byte[] th)
        {
            byte[] secret;
            using (var other = ECDiffieHellman.Create())
            {
                try
                {
                    // Exactly the DER form of an uncompressed P-256 point: no other curve, encoding or trailing bytes.
                    if (peerPub.Length != P256SpkiLength || !peerPub.AsSpan(0, P256SpkiPrefix.Length).SequenceEqual(P256SpkiPrefix))
                        throw new InvalidDataException("The peer's key is not a P-256 key.");
                    other.ImportSubjectPublicKeyInfo(peerPub, out int read);
                    if (read != peerPub.Length) throw new InvalidDataException("The peer's key is not a P-256 key.");
                    secret = mine.DeriveRawSecretAgreement(other.PublicKey);
                }
                catch (Exception e) when (e is CryptographicException or ArgumentException)
                {
                    throw new InvalidDataException("The peer's key is not a valid P-256 key.");
                }
            }
            var ikm = new byte[32 + secret.Length];
            key.Master.CopyTo(ikm);
            secret.CopyTo(ikm, 32);
            var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, th);
            _okm = HKDF.Expand(HashAlgorithmName.SHA256, prk, 88 + 64, "osmium/cluster/v2/keys"u8.ToArray());
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(ikm);
            CryptographicOperations.ZeroMemory(prk);
            AuthC = HMACSHA256.HashData(_okm.AsSpan(88, 32), [.. "osmium/cluster/v2/c-auth"u8, .. th]);
            AuthS = HMACSHA256.HashData(_okm.AsSpan(120, 32), [.. "osmium/cluster/v2/s-auth"u8, .. th]);
        }

        public void Dispose() => CryptographicOperations.ZeroMemory(_okm);
    }

    private static string OlderPeer(string who) =>
        $"The {who} runs a version of Osmium with another cluster protocol (this one speaks version {Protocol.Version}). Update Osmium on both PCs.";

    public static async Task<SecureChannel> ConnectAsync(Stream s, ClusterKey key, string myName, CancellationToken ct)
    {
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var hello = HelloBytes(ecdh.ExportSubjectPublicKeyInfo(), key.Tag);
        await WritePlainAsync(s, hello, ct);
        byte[] chBytes;
        try { chBytes = await ReadPlainAsync(s, ct); }
        catch (EndOfStreamException)
        {
            // A worker of protocol version 1 closes the connection without a word when it reads a version 2 hello.
            throw new InvalidDataException("The worker closed the connection during the handshake: it may run an older version of Osmium. Update Osmium on both PCs.");
        }
        if (chBytes[0] == Protocol.Reject)
            throw new InvalidDataException("Worker refused: " + Encoding.UTF8.GetString(chBytes, 1, chBytes.Length - 1)
                + $" (this computer uses encoder generation {Codecs.Native.EncoderGeneration.Active.Id})");
        int? version = VersionOf(chBytes);
        if (version is null) throw new InvalidDataException("Not an Osmium worker.");
        if (version != Protocol.Version) throw new InvalidDataException(OlderPeer("worker"));
        var ch = ParseHello(chBytes);
        if (!ch.Fingerprint.AsSpan().SequenceEqual(Protocol.EngineFingerprint()))
            throw new InvalidDataException("Worker runs a different Osmium engine build or encoder generation. " +
                $"This computer uses encoder generation {Codecs.Native.EncoderGeneration.Active.Id}.");
        if (!CryptographicOperations.FixedTimeEquals(ch.Tag, key.Tag)) throw new InvalidDataException("Worker belongs to a different cluster.");
        var th = Transcript(hello, chBytes);
        using var keys = new Keys(key, ecdh, ch.Pub, th);
        await WritePlainAsync(s, keys.AuthC, ct);
        byte[] ok;
        try { ok = await ReadPlainAsync(s, ct); }
        catch (EndOfStreamException) { throw new InvalidDataException("Worker refused authentication (wrong cluster key?)."); }
        if (!CryptographicOperations.FixedTimeEquals(ok, keys.AuthS)) throw new InvalidDataException("Worker failed authentication (wrong cluster key?).");
        var channel = new SecureChannel(s, keys.C2S, keys.IvC2S, keys.S2C, keys.IvS2C);
        try
        {
            await channel.SendCapsAsync(myName, 0, 0, ct);
            await channel.ReceiveCapsAsync(ct);
            return channel;
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    /// <param name="refuse">When set, the coordinator is refused with this reason once its hello has been read.</param>
    public static async Task<SecureChannel> AcceptAsync(Stream s, ClusterKey key, string myName, int slots, long mem, CancellationToken ct, string? refuse = null)
    {
        var helloBytes = await ReadPlainAsync(s, ct);
        int? version = VersionOf(helloBytes);
        if (version is null) throw new InvalidDataException("Not an Osmium peer.");
        if (refuse is not null)
        {
            await WritePlainAsync(s, [Protocol.Reject, .. Encoding.UTF8.GetBytes(refuse)], ct);
            throw new InvalidDataException("Refused: " + refuse + ".");
        }
        if (version != Protocol.Version)
        {
            await WritePlainAsync(s, [Protocol.Reject, .. Encoding.UTF8.GetBytes(
                $"it speaks cluster protocol {Protocol.Version}, this PC speaks {version}; update Osmium on both PCs")], ct);
            throw new InvalidDataException(OlderPeer("coordinator"));
        }
        var hello = ParseHello(helloBytes);
        if (!CryptographicOperations.FixedTimeEquals(hello.Tag, key.Tag))
        {
            await WritePlainAsync(s, [Protocol.Reject, .. "different cluster"u8], ct);
            throw new InvalidDataException("Client belongs to a different cluster.");
        }
        if (!hello.Fingerprint.AsSpan().SequenceEqual(Protocol.EngineFingerprint()))
        {
            await WritePlainAsync(s, [Protocol.Reject, .. "different Osmium engine build or encoder generation"u8], ct);
            throw new InvalidDataException("Client runs a different Osmium engine build or encoder generation. " +
                $"This computer uses encoder generation {Codecs.Native.EncoderGeneration.Active.Id}.");
        }
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ch = HelloBytes(ecdh.ExportSubjectPublicKeyInfo(), key.Tag);
        await WritePlainAsync(s, ch, ct);
        var th = Transcript(helloBytes, ch);
        using var keys = new Keys(key, ecdh, hello.Pub, th);
        var auth = await ReadPlainAsync(s, ct);
        if (!CryptographicOperations.FixedTimeEquals(auth, keys.AuthC)) throw new InvalidDataException("Client failed authentication.");
        await WritePlainAsync(s, keys.AuthS, ct);
        var channel = new SecureChannel(s, keys.S2C, keys.IvS2C, keys.C2S, keys.IvC2S);
        try
        {
            await channel.ReceiveCapsAsync(ct);
            await channel.SendCapsAsync(myName, slots, mem, ct);
            return channel;
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    private Task SendCapsAsync(string name, int slots, long mem, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        if (bytes.Length > 128) bytes = Encoding.UTF8.GetBytes(name[..Math.Min(name.Length, 32)]);
        return SendAsync(Protocol.Caps, new IO.BlobWriter().Bytes(bytes).U((ulong)Math.Max(0, slots)).U((ulong)Math.Max(0, mem)).ToArray(), ct);
    }

    private async Task ReceiveCapsAsync(CancellationToken ct)
    {
        var (type, body) = await ReceiveAsync(ct);
        if (type != Protocol.Caps) throw new InvalidDataException("The peer did not send its capabilities.");
        var r = new IO.BlobReader(body);
        PeerName = r.Str(128);
        PeerSlots = (int)Math.Min(r.U(), MaxPeerSlots);
        PeerMemory = (long)Math.Min(r.U(), (ulong)MaxPeerMemory);
        if (!r.End) throw new InvalidDataException("Unexpected bytes after the capabilities.");
    }

    // ------------------------------------------------------------------ encrypted frames

    private static void Nonce(Span<byte> nonce, byte[] iv, ulong seq)
    {
        iv.CopyTo(nonce);
        ulong x = BinaryPrimitives.ReadUInt64BigEndian(nonce[4..]) ^ seq;
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], x);
    }

    public async Task SendAsync(byte type, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (body.Length + 1 > Protocol.MaxFrame) throw new ArgumentException("Frame too large; send in chunks.");
        await _sendLock.WaitAsync(ct);
        try
        {
            int plainLen = body.Length + 1;
            var frame = new byte[4 + plainLen + 16];
            BinaryPrimitives.WriteInt32LittleEndian(frame, plainLen + 16);
            var plain = new byte[plainLen];
            plain[0] = type;
            body.Span.CopyTo(plain.AsSpan(1));
            if (_broken) throw new IOException("The connection broke during an earlier send.");
            var nonce = new byte[12];
            Nonce(nonce, _sendIv, _sendSeq++);
            _send.Encrypt(nonce, plain, frame.AsSpan(4, plainLen), frame.AsSpan(4 + plainLen, 16), frame.AsSpan(0, 4));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(WriteTimeout);
            try
            {
                await _s.WriteAsync(frame, deadline.Token);
                await _s.FlushAsync(deadline.Token);
            }
            catch (Exception e)
            {
                // Part of the frame may have been sent, and its sequence number is used: no later frame can follow.
                _broken = true;
                if (e is OperationCanceledException && !ct.IsCancellationRequested)
                    throw new IOException($"The peer read nothing for {WriteTimeout.TotalSeconds:0} s.", e);
                throw;
            }
        }
        finally { _sendLock.Release(); }
    }

    public async Task<(byte Type, byte[] Body)> ReceiveAsync(CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(IdleTimeout);
        var len = new byte[4];
        var data = Array.Empty<byte>();
        int n;
        try
        {
            await _s.ReadExactlyAsync(len, idle.Token);
            n = BinaryPrimitives.ReadInt32LittleEndian(len);
            if (n < 17 || n > Protocol.MaxFrame + 16) throw new InvalidDataException("Invalid frame length.");
            data = new byte[n];
            await _s.ReadExactlyAsync(data, idle.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"The peer sent nothing for {IdleTimeout.TotalSeconds:0} s.", e);
        }
        var plain = new byte[n - 16];
        var nonce = new byte[12];
        Nonce(nonce, _recvIv, _recvSeq++);
        try { _recv.Decrypt(nonce, data.AsSpan(0, n - 16), data.AsSpan(n - 16), plain, len); }
        catch (AuthenticationTagMismatchException) { throw new InvalidDataException("Frame failed authentication (tampering or replay)."); }
        return (plain[0], plain[1..]);
    }

    /// <summary>Sends a large payload as Begin header + 1 MiB data chunks + End.</summary>
    public async Task SendLargeAsync(byte begin, byte[] header, byte data, byte end, ulong taskId, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        await SendAsync(begin, header, ct);
        for (int off = 0; off < payload.Length; off += Protocol.Chunk)
        {
            int n = Math.Min(Protocol.Chunk, payload.Length - off);
            var b = new byte[8 + n];
            BinaryPrimitives.WriteUInt64LittleEndian(b, taskId);
            payload.Span.Slice(off, n).CopyTo(b.AsSpan(8));
            await SendAsync(data, b, ct);
        }
        var e = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(e, taskId);
        await SendAsync(end, e, ct);
    }

    public async ValueTask DisposeAsync()
    {
        try { await _s.DisposeAsync(); } catch (IOException) { } catch (SocketException) { }
        _send.Dispose();
        _recv.Dispose();
        CryptographicOperations.ZeroMemory(_sendIv);
        CryptographicOperations.ZeroMemory(_recvIv);
        _sendLock.Dispose();
    }
}
