using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

using Grpc.Net.Client;

using Microsoft.Win32.SafeHandles;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The test's own account, connecting to the service with a restricted token (<c>CreateRestrictedToken</c>) whose only
/// restricting SID is the account itself, and without privileges. Such a caller can open the service's pipe (granted to
/// the account), but not a folder that grants access only to a group such as Authenticated Users, which the
/// unrestricted service process still can. So it tells apart writing as the caller from writing as the service, without
/// a second account or elevation.
/// </summary>
internal sealed partial class RestrictedCaller : IDisposable
{
    private const uint DisableMaxPrivilege = 0x1;

    private static readonly SecurityIdentifier AuthenticatedUsers = new(WellKnownSidType.AuthenticatedUserSid, null);

    private readonly SafeAccessTokenHandle _token;

    private RestrictedCaller(SafeAccessTokenHandle token) => _token = token;

    /// <summary>A restricted version of the current process token.</summary>
    public static RestrictedCaller Create()
    {
        using var current = WindowsIdentity.GetCurrent(TokenAccessLevels.Duplicate | TokenAccessLevels.Query | TokenAccessLevels.AssignPrimary);
        var user = new byte[current.User!.BinaryLength];
        current.User.GetBinaryForm(user, 0);
        var pinned = GCHandle.Alloc(user, GCHandleType.Pinned);
        try
        {
            var restricting = new SidAndAttributes { Sid = pinned.AddrOfPinnedObject(), Attributes = 0 };
            if (!CreateRestrictedToken(current.AccessToken, DisableMaxPrivilege, 0, IntPtr.Zero, 0, IntPtr.Zero, 1, ref restricting, out var token))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            }

            return new RestrictedCaller(token);
        }
        finally
        {
            pinned.Free();
        }
    }

    /// <summary>
    /// A folder that Authenticated Users (and so the service process) may change, but this restricted caller may not:
    /// its protected DACL has no entry for the account itself.
    /// </summary>
    public static void DenyToRestrictedCallers(string folder)
    {
        var directory = Directory.CreateDirectory(folder);
        var security = new System.Security.AccessControl.DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            AuthenticatedUsers,
            System.Security.AccessControl.FileSystemRights.FullControl,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            System.Security.AccessControl.PropagationFlags.None,
            System.Security.AccessControl.AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    /// <summary>A channel to <paramref name="pipeName"/> whose pipe is opened while impersonating the restricted token.</summary>
    public GrpcChannel CreateChannel(string pipeName)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = (_, _) => ValueTask.FromResult<Stream>(WindowsIdentity.RunImpersonated(_token, () =>
            {
                var pipe = new NamedPipeClientStream(
                    ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.WriteThrough, TokenImpersonationLevel.Impersonation);
                try
                {
                    pipe.Connect(5000);
                    return pipe;
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
            })),
        };
        return GrpcChannel.ForAddress("http://shadow-backup", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true });
    }

    public void Dispose() => _token.Dispose();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateRestrictedToken(
        SafeAccessTokenHandle existingTokenHandle,
        uint flags,
        uint disableSidCount,
        IntPtr sidsToDisable,
        uint deletePrivilegeCount,
        IntPtr privilegesToDelete,
        uint restrictedSidCount,
        ref SidAndAttributes sidsToRestrict,
        out SafeAccessTokenHandle newTokenHandle);

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }
}
