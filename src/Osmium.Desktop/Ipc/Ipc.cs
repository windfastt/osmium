using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Osmium.Desktop.Serialization;

namespace Osmium.Desktop.Ipc;

/// <summary>Message sent from a short-lived secondary instance (e.g. an Explorer verb) to the running tray app.</summary>
public sealed record IpcMessage
{
    public int V { get; init; } = 1;
    /// <summary>invoke | show | quit | ping</summary>
    public string Type { get; init; } = "invoke";
    /// <summary>compress-dialog | compress-quick | extract-here | extract-to | open | test | sendto</summary>
    public string? Verb { get; init; }
    public string? Profile { get; init; }
    public string[] Args { get; init; } = [];
    public string? Cwd { get; init; }
    public string? Page { get; init; }
}

public static partial class IpcProtocol
{
    public const int MaxMessage = 4 << 20;

    /// <summary>The most paths one message may carry (an Explorer selection; the coalescer caps a batch the same).</summary>
    public const int MaxArgs = 10_000;

    /// <summary>The kinds of message the running instance takes.</summary>
    public static IReadOnlySet<string> Types { get; } = new HashSet<string>(StringComparer.Ordinal) { "invoke", "show", "quit", "ping" };

    /// <summary>
    /// Refuses a message that is not one a forwarding instance sends: an unknown kind, too many paths, and any path or
    /// text that is null, empty, holds a NUL character or is not absolute (a relative path would be resolved against the
    /// running instance's folder). Throws <see cref="InvalidDataException"/>.
    /// </summary>
    public static void Validate(IpcMessage m)
    {
        static bool Bad(string? s) => s is not null && (s.Length > 32_767 || s.Contains('\0'));
        if (m.V != 1) return; // answered with a version error by the server
        if (m.Type is null || !Types.Contains(m.Type)) throw new InvalidDataException("Unknown IPC message type.");
        if (m.Args is null || m.Args.Length > MaxArgs) throw new InvalidDataException("Too many IPC arguments.");
        foreach (var a in m.Args)
            if (string.IsNullOrEmpty(a) || a.Contains('\0') || !Path.IsPathFullyQualified(a)) throw new InvalidDataException("IPC paths must be absolute.");
        // Device and volume paths and alternate data streams are refused as on the command line.
        if (m.Args.Any(a => Shell.ShellPaths.Accept(a) is null)) throw new InvalidDataException("IPC paths must name files or folders.");
        if (Bad(m.Verb) || Bad(m.Profile) || Bad(m.Cwd) || Bad(m.Page)) throw new InvalidDataException("Invalid IPC text.");
    }
    private static JsonTypeInfo<IpcMessage> Json => DesktopIpcJson.Default.IpcMessage;

    public static string PipeName(string userKey, int sessionId) => $"Osmium.App.{Sanitize(userKey)}.{sessionId}";

    private static string Sanitize(string s) => new(s.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());

    public static async Task WriteAsync(Stream s, IpcMessage m, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(m, Json);
        if (body.Length > MaxMessage) throw new InvalidDataException("IPC message too large.");
        var len = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, body.Length);
        await s.WriteAsync(len, ct);
        await s.WriteAsync(body, ct);
        await s.FlushAsync(ct);
    }

    public static async Task<IpcMessage?> ReadAsync(Stream s, CancellationToken ct)
    {
        var len = new byte[4];
        try { await s.ReadExactlyAsync(len, ct); } catch (EndOfStreamException) { return null; }
        int n = BinaryPrimitives.ReadInt32LittleEndian(len);
        if (n <= 0 || n > MaxMessage) throw new InvalidDataException("Invalid IPC message length.");
        var body = new byte[n];
        await s.ReadExactlyAsync(body, ct);
        return JsonSerializer.Deserialize(body, Json) ?? throw new InvalidDataException("Empty IPC message.");
    }

    /// <summary>
    /// Forwards a message to the primary instance. Returns false if no primary instance answered, or if the pipe that
    /// answered is not one this user's instance serves (<see cref="ServedForThisUser"/>). The client lets the server
    /// identify it but never act as it (Identification impersonation level). <paramref name="connected"/> gets the
    /// running instance's process id once connected (0 when it cannot be read), before the message is sent: the
    /// forwarder hands the foreground right to that process only.
    /// </summary>
    public static async Task<bool> ForwardAsync(string pipeName, IpcMessage m, TimeSpan timeout, CancellationToken ct = default, Action<int>? connected = null)
    {
        try
        {
            // On Windows the owner check is made below, by the token user; elsewhere the system's own check applies.
            var options = PipeOptions.Asynchronous | (OperatingSystem.IsWindows() ? PipeOptions.None : PipeOptions.CurrentUserOnly);
            await using var c = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, options, TokenImpersonationLevel.Identification);
            await c.ConnectAsync((int)timeout.TotalMilliseconds, ct);
            if (OperatingSystem.IsWindows() && !ServedForThisUser(c)) return false;
            connected?.Invoke(OperatingSystem.IsWindows() && GetNamedPipeServerProcessId(c.SafePipeHandle, out uint pid) ? (int)pid : 0);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            ct = deadline.Token;
            await WriteAsync(c, m, ct);
            var reply = await ReadAsync(c, ct);
            return reply?.Type == "ok";
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>The SID that owns a pipe made by an elevated member of Administrators (Windows' default owner for it).</summary>
    public const string AdministratorsSid = "S-1-5-32-544";

    /// <summary>
    /// Whether a pipe owned by <paramref name="pipeOwner"/> is one this user's instance serves, for a client whose token
    /// user is <paramref name="tokenUser"/> and whose token owner is <paramref name="tokenOwner"/>. The instance names its
    /// pipe's access by its token user (<see cref="CreateServer"/>); the pipe's owner is that user, or Administrators when
    /// the instance runs elevated. So an elevated forwarder (token owner Administrators) reaches a normal instance (pipe
    /// owner the user) and a normal forwarder reaches an elevated one. Only an elevated member of Administrators can
    /// create a pipe owned by Administrators, and such a process controls the computer anyway.
    /// </summary>
    public static bool TrustedPipeOwner(string? pipeOwner, string? tokenUser, string? tokenOwner) =>
        pipeOwner is { Length: > 0 }
        && (pipeOwner == tokenUser || pipeOwner == tokenOwner || pipeOwner == AdministratorsSid);

    /// <summary>The connected pipe's owner checked against this process's token (<see cref="TrustedPipeOwner"/>).</summary>
    [SupportedOSPlatform("windows")]
    private static bool ServedForThisUser(NamedPipeClientStream pipe)
    {
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        using var me = WindowsIdentity.GetCurrent();
        return TrustedPipeOwner(owner?.Value, me.User?.Value, me.Owner?.Value);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    /// <summary>
    /// The pipe the primary instance serves, on Windows: the current user may connect, the network may not, and only
    /// the first instance may create the pipe (a process that created it first is refused instead of serving beside
    /// it). <paramref name="first"/>: this is the server's first instance.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static NamedPipeServerStream CreateServer(string pipeName, bool first, int maxInstances)
    {
        var security = new PipeSecurity();
        var user = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("The current user has no SID.");
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte, options, 0, 0, security);
    }
}

/// <summary>
/// The primary instance's pipe server. It stays up whatever a client does: each connection is handled with a deadline
/// for its message, at most <see cref="MaxConcurrent"/> at once, every pipe instance is disposed on every path, and a
/// failure to create the pipe is retried with a bounded back-off instead of ending the server. On Windows the pipe is
/// created by <see cref="IpcProtocol.CreateServer"/> (current user only, no network, first instance only);
/// <paramref name="createPipe"/> replaces that in tests.
/// </summary>
public sealed class IpcServer(string pipeName, Func<IpcMessage, Task> onMessage, Func<string, bool, NamedPipeServerStream>? createPipe = null) : IAsyncDisposable
{
    /// <summary>Connections handled at the same time; further clients wait for a free one.</summary>
    public const int MaxConcurrent = 4;

    /// <summary>How long a connected client has to send its message.</summary>
    public static TimeSpan ReadDeadline { get; set; } = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _slots = new(MaxConcurrent, MaxConcurrent);
    private Task? _loop;
    private bool _first = true;

    /// <summary>Raised when the first pipe instance could not be created because another process already serves the
    /// name (the server then keeps trying).</summary>
    public event Action<string>? Problem;

    public void Start() => _loop = Task.Run(() => LoopAsync(_cts.Token));

    private NamedPipeServerStream Create()
    {
        bool first = _first;
        var pipe = createPipe?.Invoke(pipeName, first)
            ?? (OperatingSystem.IsWindows()
                ? IpcProtocol.CreateServer(pipeName, first, MaxConcurrent + 1)
                : new NamedPipeServerStream(pipeName, PipeDirection.InOut, MaxConcurrent + 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly));
        _first = false;
        return pipe;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var backOff = TimeSpan.FromMilliseconds(100);
        while (!ct.IsCancellationRequested)
        {
            try { await _slots.WaitAsync(ct); }
            catch (OperationCanceledException) { return; }
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = Create();
                await pipe.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                _slots.Release();
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                pipe?.Dispose();
                _slots.Release();
                Problem?.Invoke(e.Message);
                try { await Task.Delay(backOff, ct); } catch (OperationCanceledException) { return; }
                backOff = TimeSpan.FromTicks(Math.Min(backOff.Ticks * 2, TimeSpan.FromSeconds(5).Ticks));
                continue;
            }
            backOff = TimeSpan.FromMilliseconds(100);
            _ = HandleAsync(pipe, ct);
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await using (pipe)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(ReadDeadline);
                try
                {
                    var m = await IpcProtocol.ReadAsync(pipe, deadline.Token);
                    if (m is null) return;
                    if (m.V != 1) { await IpcProtocol.WriteAsync(pipe, new IpcMessage { Type = "error", Verb = "version" }, deadline.Token); return; }
                    IpcProtocol.Validate(m); // a message no forwarder sends is dropped without an answer
                    if (m.Type != "ping") await onMessage(m);
                    await IpcProtocol.WriteAsync(pipe, new IpcMessage { Type = "ok" }, deadline.Token);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException or OperationCanceledException) { }
            }
        }
        finally { _slots.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop is not null) try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
    }
}

public sealed record InvocationBatch(string Verb, string? Profile, IReadOnlyList<string> Paths);

/// <summary>
/// Explorer starts one process per selected file even with MultiSelectModel=Player. Invocations with the same
/// (verb, profile) arriving within a sliding window are merged into one batch (BLUEPRINT §12.3).
/// </summary>
public sealed class InvocationCoalescer(TimeSpan window, TimeSpan maxWait, int maxPaths = 10_000, Func<DateTime>? clock = null)
{
    private sealed class Pending
    {
        public required string Verb;
        public string? Profile;
        public DateTime Opened, Last;
        public readonly List<string> Paths = [];
        public readonly HashSet<string> Seen = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);
    private readonly Dictionary<(string, string?), Pending> _pending = [];
    private readonly object _lock = new();

    public void Add(IpcMessage m)
    {
        if (m.Verb is null) return;
        lock (_lock)
        {
            var key = (m.Verb, m.Profile);
            var now = _now();
            if (!_pending.TryGetValue(key, out var p)) _pending[key] = p = new Pending { Verb = m.Verb, Profile = m.Profile, Opened = now };
            p.Last = now;
            foreach (var a in m.Args)
            {
                var full = Path.GetFullPath(a);
                if (p.Paths.Count < maxPaths && p.Seen.Add(full)) p.Paths.Add(full);
            }
        }
    }

    /// <summary>Whether invocations wait to be batched.</summary>
    public bool HasPending { get { lock (_lock) return _pending.Count > 0; } }

    public List<InvocationBatch> Due()
    {
        var due = new List<InvocationBatch>();
        lock (_lock)
        {
            var now = _now();
            foreach (var (key, p) in _pending.ToList())
            {
                if (now - p.Last >= window || now - p.Opened >= maxWait || p.Paths.Count >= maxPaths)
                {
                    due.Add(new InvocationBatch(p.Verb, p.Profile, p.Paths));
                    _pending.Remove(key);
                }
            }
        }
        return due;
    }

    /// <summary>Output archive name for a quick-compress batch (one item, common parent, or dated name).</summary>
    public static string ArchiveNameFor(IReadOnlyList<string> paths) => ArchiveNameFor(paths, ".osa");

    /// <summary>
    /// The new archive's path for <paramref name="paths"/> with <paramref name="extension"/> (".osa" or ".zip"): one item
    /// gives its name (a file without its extension, a dot-file such as ".gitignore" whole, a drive root "Archive"),
    /// several in one folder that folder's name, several folders a dated name. It goes next to the first item, or in
    /// <paramref name="folder"/> when given, and is made unique once, in that final folder.
    /// </summary>
    public static string ArchiveNameFor(IReadOnlyList<string> paths, string extension, string? folder = null)
    {
        string dir, name;
        if (paths.Count == 1)
        {
            string p = Trim(paths[0]);
            dir = Path.GetDirectoryName(p) ?? p;
            name = IsRoot(p) ? "Archive"
                : File.Exists(p) && Path.GetFileNameWithoutExtension(p) is { Length: > 0 } stem && !p.EndsWith('.') ? stem
                : Path.GetFileName(p);
        }
        else
        {
            var parents = ParentsOf(paths);
            dir = parents.Count > 0 ? parents[0] : Path.GetTempPath();
            name = parents.Count == 1 && !IsRoot(parents[0]) ? Path.GetFileName(Trim(parents[0])) : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Archive {DateTime.Now:yyyy-MM-dd HHmm}");
        }
        if (string.IsNullOrWhiteSpace(name)) name = "Archive";
        return Unique(Path.Combine(folder ?? dir, name + extension));
    }

    /// <summary>The distinct folders the items lie in (more than one: a quick-compress batch asks where to save).</summary>
    public static IReadOnlyList<string> ParentsOf(IReadOnlyList<string> paths) =>
        paths.Select(p => Trim(p)).Select(p => Path.GetDirectoryName(p) ?? p).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string Trim(string p)
    {
        string t = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return t.Length == 0 || t.EndsWith(':') ? p : t;
    }

    private static bool IsRoot(string p) => Path.GetPathRoot(p) is { Length: > 0 } root && Path.TrimEndingDirectorySeparator(root) == Path.TrimEndingDirectorySeparator(p);

    /// <summary><paramref name="path"/>, or "name (2).ext", "name (3).ext"… when a file or folder of that name exists.</summary>
    public static string Unique(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            var c = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(c) && !Directory.Exists(c)) return c;
        }
    }
}
