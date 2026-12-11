using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Osmium.Desktop.Ipc;

namespace Osmium.Desktop.Tests;

/// <summary>
/// A forwarder and the running instance of the same user find each other whether either runs elevated: setup and
/// uninstall end a normal tray with an elevated <c>--quit</c>, and a normal Explorer verb reaches an elevated tray.
/// </summary>
public partial class IpcElevationTests
{
    private const string User = "S-1-5-21-1-2-3-1001", Other = "S-1-5-21-1-2-3-1002";

    [Theory]
    [InlineData(User, User, User, true)] // both normal
    [InlineData(User, User, IpcProtocol.AdministratorsSid, true)] // elevated forwarder, normal instance
    [InlineData(IpcProtocol.AdministratorsSid, User, User, true)] // normal forwarder, elevated instance
    [InlineData(Other, User, User, false)] // another user's pipe
    [InlineData(Other, User, IpcProtocol.AdministratorsSid, false)]
    [InlineData(null, User, User, false)]
    [InlineData("", User, User, false)]
    public void ThePipeIsTrustedByItsOwner(string? owner, string user, string tokenOwner, bool trusted) =>
        Assert.Equal(trusted, IpcProtocol.TrustedPipeOwner(owner, user, tokenOwner));

    /// <summary>
    /// The two tokens of an administrator under UAC differ in their owner: Administrators for the elevated one, the user
    /// for the normal one; that owner is what a new pipe gets. Two copies of this process's token with those owners
    /// stand for them, one serving the pipe and one forwarding, in both directions.
    /// </summary>
    [Fact]
    public async Task AnElevatedForwarderReachesANormalInstanceAndTheReverse()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("token owners and pipe security exist on Windows only"); return; }
        using var me = WindowsIdentity.GetCurrent();
        using var elevated = TokenOwnedBy(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        if (elevated is null) { Assert.Skip("this process is not an elevated administrator, so it cannot make an elevated token's owner"); return; }
        using var normal = TokenOwnedBy(me.User!)!;

        Assert.True(await ForwardAsync(server: normal, client: elevated), "an elevated forwarder did not reach a normal instance");
        Assert.True(await ForwardAsync(server: elevated, client: normal), "a normal forwarder did not reach an elevated instance");
    }

    [SupportedOSPlatform("windows")]
    private static async Task<bool> ForwardAsync(WindowsIdentity server, WindowsIdentity client)
    {
        var ct = TestContext.Current.CancellationToken;
        string name = IpcProtocol.PipeName("elev-" + Guid.NewGuid().ToString("N")[..8], 1);
        await using var pipe = WindowsIdentity.RunImpersonated(server.AccessToken, () => IpcProtocol.CreateServer(name, first: true, maxInstances: 1));
        var serving = Task.Run(async () =>
        {
            await pipe.WaitForConnectionAsync(ct);
            if (await IpcProtocol.ReadAsync(pipe, ct) is not null) await IpcProtocol.WriteAsync(pipe, new IpcMessage { Type = "ok" }, ct);
        }, ct);
        bool ok = await WindowsIdentity.RunImpersonatedAsync(client.AccessToken,
            () => IpcProtocol.ForwardAsync(name, new IpcMessage { Type = "quit" }, TimeSpan.FromSeconds(10), ct));
        if (ok) await serving.WaitAsync(TimeSpan.FromSeconds(10), ct);
        return ok;
    }

    /// <summary>An impersonation copy of this process's token whose owner is <paramref name="owner"/>, or null when this
    /// token may not name that owner (a group it does not hold as an owner).</summary>
    [SupportedOSPlatform("windows")]
    private static WindowsIdentity? TokenOwnedBy(SecurityIdentifier owner)
    {
        using var me = WindowsIdentity.GetCurrent(TokenAccessLevels.Duplicate | TokenAccessLevels.Query);
        if (!DuplicateTokenEx(me.AccessToken, TokenAllAccess, 0, SecurityImpersonation, TokenImpersonation, out var copy))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        using (copy)
        {
            var sid = new byte[owner.BinaryLength];
            owner.GetBinaryForm(sid, 0);
            // TOKEN_OWNER: a pointer to the SID, followed here by the SID itself.
            nint block = Marshal.AllocHGlobal(nint.Size + sid.Length);
            try
            {
                Marshal.WriteIntPtr(block, block + nint.Size);
                Marshal.Copy(sid, 0, block + nint.Size, sid.Length);
                if (!SetTokenInformation(copy, TokenOwnerClass, block, nint.Size + sid.Length))
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error == ErrorInvalidOwner) return null;
                    throw new System.ComponentModel.Win32Exception(error);
                }
            }
            finally { Marshal.FreeHGlobal(block); }
            return new WindowsIdentity(copy.DangerousGetHandle());
        }
    }

    private const uint TokenAllAccess = 0xF01FF;
    private const int SecurityImpersonation = 2, TokenImpersonation = 2, TokenOwnerClass = 4, ErrorInvalidOwner = 1307;

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(SafeAccessTokenHandle existing, uint access, nint attributes, int level, int type,
        out SafeAccessTokenHandle copy);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetTokenInformation(SafeAccessTokenHandle token, int infoClass, nint info, int length);
}
