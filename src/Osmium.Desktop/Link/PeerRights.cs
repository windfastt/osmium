using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Osmium.Desktop.Link;

/// <summary>What one end of the link knows about a process: its image's final path, its Windows session, its integrity
/// level (the mandatory label's RID: 0x2000 medium, 0x3000 high) and whether its token is elevated.</summary>
public sealed record PeerIdentity(string? Image, int Session, int Integrity, bool Elevated);

/// <summary>
/// Each end checks the other before anything else is sent: the peer's image must be the program folder's other
/// executable as a whole path (<see cref="ProgramFiles"/>), and its rights must equal this process's: the same Windows
/// session, the same integrity level and the same elevation. So a medium-integrity window, which any program can drive
/// through UI Automation, never reaches an elevated job manager, and the reverse. A refusal is logged and explained.
/// </summary>
public static partial class PeerRights
{
    /// <summary>What the window process says in its native box when the rights differ.</summary>
    public const string DifferentRights = "Osmium's window and Osmium itself run with different rights, for example one of them as administrator. Exit Osmium and start it again.";

    /// <summary>What the window process says when the two programs' versions differ.</summary>
    public const string Mismatch = "Osmium's program files do not match. Reinstall Osmium.";

    /// <summary>Null when <paramref name="peer"/> may be linked with <paramref name="self"/>; otherwise why not (for the
    /// log). <paramref name="expectedImage"/> is the peer executable's name in <paramref name="folder"/>.</summary>
    public static string? Check(PeerIdentity self, PeerIdentity? peer, string folder, string expectedImage)
    {
        if (peer is null) return "the other process could not be examined";
        if (peer.Image is null || !ProgramFiles.IsWholePath(peer.Image, folder, expectedImage))
            return $"the other process is not {expectedImage} from the program folder ({peer.Image ?? "unknown image"})";
        if (peer.Session != self.Session) return $"the other process runs in Windows session {peer.Session}, this one in {self.Session}";
        if (peer.Integrity != self.Integrity)
            return $"the other process runs at integrity level 0x{peer.Integrity:X}, this one at 0x{self.Integrity:X}";
        if (peer.Elevated != self.Elevated)
            return peer.Elevated ? "the other process runs as administrator and this one does not" : "this process runs as administrator and the other does not";
        return null;
    }

    /// <summary>This process's identity.</summary>
    [SupportedOSPlatform("windows")]
    public static PeerIdentity? Self() => Query(Environment.ProcessId);

    /// <summary>The identity of process <paramref name="processId"/>, or null when it cannot be examined.</summary>
    [SupportedOSPlatform("windows")]
    public static unsafe PeerIdentity? Query(int processId)
    {
        nint process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (process == 0) return null;
        try
        {
            string? image = null;
            char* buffer = stackalloc char[1024];
            uint length = 1024;
            if (QueryFullProcessImageNameW(process, 0, buffer, ref length))
                image = ProgramFiles.FinalPathOf(new string(buffer, 0, (int)length));
            if (!ProcessIdToSessionId((uint)processId, out uint session)) return null;
            if (!OpenProcessToken(process, TokenQuery, out nint token)) return null;
            try
            {
                uint elevation = 0;
                if (!GetTokenInformation(token, TokenElevation, &elevation, sizeof(uint), out _)) return null;
                byte* label = stackalloc byte[256];
                if (!GetTokenInformation(token, TokenIntegrityLevel, label, 256, out _)) return null;
                nint sid = *(nint*)label; // TOKEN_MANDATORY_LABEL.Label.Sid
                byte count = *GetSidSubAuthorityCount(sid);
                int integrity = count == 0 ? 0 : (int)*GetSidSubAuthority(sid, (uint)(count - 1));
                return new PeerIdentity(image, (int)session, integrity, elevation != 0);
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000, TokenQuery = 0x0008;
    private const int TokenElevation = 20, TokenIntegrityLevel = 25;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(nint process, uint flags, char* name, ref uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformation(nint token, int infoClass, void* info, uint length, out uint returned);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial byte* GetSidSubAuthorityCount(nint sid);

    [LibraryImport("advapi32.dll")]
    private static unsafe partial uint* GetSidSubAuthority(nint sid, uint index);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
