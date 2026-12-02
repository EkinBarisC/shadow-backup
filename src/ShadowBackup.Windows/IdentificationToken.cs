using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;

using Microsoft.Win32.SafeHandles;

namespace ShadowBackup.Windows;

/// <summary>
/// Identification-level tokens: tokens that say who an account is and which groups it has, for
/// <see cref="ReadAccess.IsGranted(SafeAccessTokenHandle, byte[])"/>, but that cannot be used to act as the account.
/// The service checks what a plan's owner may read with one (ADR 0008), also while the owner is logged off.
/// </summary>
public static partial class IdentificationToken
{
    private const int MsV1_0S4ULogon = 12;
    private const int NetworkLogon = 3;
    private const uint TokenQuery = 0x0008;
    private const uint TokenDuplicate = 0x0002;
    private const int SecurityIdentification = 1;
    private const int TokenImpersonation = 2;
    private const string LocalPackage = "MICROSOFT_AUTHENTICATION_PACKAGE_V1_0";
    private const int StatusLogonFailure = unchecked((int)0xC000006D);
    private const int StatusAccountRestriction = unchecked((int)0xC000006E);
    private const int StatusAccountDisabled = unchecked((int)0xC0000072);
    private const int StatusAccountExpired = unchecked((int)0xC0000193);
    private const int StatusAccountLockedOut = unchecked((int)0xC0000234);
    private const int StatusNoSuchUser = unchecked((int)0xC0000064);

    /// <summary>
    /// Logs the account on with S4U ("service for user"), without its password, and returns an identification-level
    /// token for it. Local accounts (Microsoft accounts are local accounts linked to one) use
    /// <c>MSV1_0_S4U_LOGON</c>; domain accounts use Kerberos S4U. It works whether or not the account is logged on.
    /// </summary>
    /// <remarks>
    /// It is a network logon: the token has the account's own and group SIDs plus NETWORK, not INTERACTIVE or the
    /// logon session SID, and an administrator account has Administrators enabled (no UAC filtering). Without
    /// <c>SeTcbPrivilege</c> Windows returns an identification token anyway; with it (LocalSystem), the token is
    /// reduced to identification level here, so the caller never holds a token it could act as the account with.
    /// </remarks>
    /// <param name="account">The account's SID.</param>
    /// <exception cref="UnauthorizedAccessException">Windows refused: the account no longer exists, is disabled,
    /// expired or locked out, or the logon failed otherwise. The message says which, naming the account.</exception>
    public static WindowsIdentity OfAccount(SecurityIdentifier account)
    {
        ArgumentNullException.ThrowIfNull(account);
        string name;
        try
        {
            name = ((NTAccount)account.Translate(typeof(NTAccount))).Value;
        }
        catch (IdentityNotMappedException)
        {
            throw new UnauthorizedAccessException($"The account {account.Value} no longer exists on this PC or its domain.");
        }

        var separator = name.IndexOf('\\', StringComparison.Ordinal);
        var domain = separator < 0 ? Environment.MachineName : name[..separator];
        var user = separator < 0 ? name : name[(separator + 1)..];
        if (string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return Identification(LogonLocal(user, domain, name), name);
        }

        // A domain account: Kerberos S4U, by user principal name (what WindowsIdentity's UPN constructor does).
        WindowsIdentity kerberos;
        try
        {
            kerberos = new WindowsIdentity(UserPrincipalName(name) ?? $"{user}@{domain}");
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or ArgumentException)
        {
            throw new UnauthorizedAccessException($"Windows did not log on {name} to check its access: {ex.Message}", ex);
        }

        using (kerberos)
        {
            return Copy(kerberos.AccessToken);
        }
    }

    /// <summary>An identification-level copy of <paramref name="token"/> (for example a caller's impersonation token), owned by the caller.</summary>
    /// <exception cref="Win32Exception">The token cannot be duplicated (it lacks TOKEN_DUPLICATE access).</exception>
    public static WindowsIdentity Copy(SafeAccessTokenHandle token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (!DuplicateTokenEx(token, TokenQuery | TokenDuplicate, IntPtr.Zero, SecurityIdentification, TokenImpersonation, out var copy))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        using (copy)
        {
            // WindowsIdentity keeps its own duplicate of the handle.
            return new WindowsIdentity(copy.DangerousGetHandle());
        }
    }

    private static WindowsIdentity Identification(SafeAccessTokenHandle token, string account)
    {
        using (token)
        {
            try
            {
                return Copy(token);
            }
            catch (Win32Exception ex)
            {
                throw new UnauthorizedAccessException($"Windows logged on {account}, but its token cannot be used: {ex.Message}", ex);
            }
        }
    }

    private static unsafe SafeAccessTokenHandle LogonLocal(string user, string domain, string account)
    {
        var status = LsaConnectUntrusted(out var lsa);
        if (status != 0)
        {
            throw new UnauthorizedAccessException($"Cannot reach Windows' logon service to check what {account} may read: {Message(status)}");
        }

        try
        {
            var packageName = Encoding.ASCII.GetBytes(LocalPackage);
            uint package;
            fixed (byte* packageBytes = packageName)
            {
                var lsaName = new LsaString { Length = (ushort)packageName.Length, MaximumLength = (ushort)packageName.Length, Buffer = (IntPtr)packageBytes };
                status = LsaLookupAuthenticationPackage(lsa, in lsaName, out package);
            }

            if (status != 0)
            {
                throw new UnauthorizedAccessException($"Cannot reach Windows' local logon package: {Message(status)}");
            }

            // MSV1_0_S4U_LOGON followed by the two strings it points to, in one buffer.
            var userBytes = Encoding.Unicode.GetBytes(user);
            var domainBytes = Encoding.Unicode.GetBytes(domain);
            var header = sizeof(MsV1_0S4ULogonRequest);
            var length = header + userBytes.Length + domainBytes.Length;
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                var request = (MsV1_0S4ULogonRequest*)buffer;
                request->MessageType = MsV1_0S4ULogon;
                request->Flags = 0;
                request->UserPrincipalName = new UnicodeString { Length = (ushort)userBytes.Length, MaximumLength = (ushort)userBytes.Length, Buffer = buffer + header };
                request->DomainName = new UnicodeString { Length = (ushort)domainBytes.Length, MaximumLength = (ushort)domainBytes.Length, Buffer = buffer + header + userBytes.Length };
                Marshal.Copy(userBytes, 0, buffer + header, userBytes.Length);
                Marshal.Copy(domainBytes, 0, buffer + header + userBytes.Length, domainBytes.Length);

                var originBytes = "ShadowBackup"u8;
                var source = default(TokenSource);
                "ShadowBk"u8.CopyTo(new Span<byte>(source.SourceName, 8));
                fixed (byte* origin = originBytes)
                {
                    var originName = new LsaString { Length = (ushort)originBytes.Length, MaximumLength = (ushort)originBytes.Length, Buffer = (IntPtr)origin };
                    status = LsaLogonUser(
                        lsa, in originName, NetworkLogon, package, buffer, (uint)length, IntPtr.Zero, in source,
                        out var profile, out _, out _, out var token, out _, out var subStatus);
                    if (profile != IntPtr.Zero)
                    {
                        _ = LsaFreeReturnBuffer(profile);
                    }

                    if (status != 0)
                    {
                        token.Dispose();
                        throw new UnauthorizedAccessException($"Windows did not log on {account} to check what it may read: {Refusal(status, subStatus)}");
                    }

                    return token;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            _ = LsaDeregisterLogonProcess(lsa);
        }
    }

    private static string Refusal(int status, int subStatus) => (status, subStatus) switch
    {
        (StatusAccountRestriction, StatusAccountDisabled) => "the account is disabled.",
        (StatusAccountRestriction, StatusAccountExpired) or (StatusAccountExpired, _) => "the account has expired.",
        (StatusAccountLockedOut, _) => "the account is locked out.",
        (StatusLogonFailure, _) or (StatusNoSuchUser, _) => "Windows does not know the account.",
        _ => Message(status),
    };

    private static string Message(int status) => new Win32Exception(LsaNtStatusToWinError(status)).Message;

    /// <summary>The user principal name of a domain account (<c>DOMAIN\user</c>), or null when the domain cannot say.</summary>
    private static string? UserPrincipalName(string samName)
    {
        const int NameSamCompatible = 2;
        const int NameUserPrincipal = 8;
        var buffer = new char[1024];
        var size = (uint)buffer.Length;
        return TranslateNameW(samName, NameSamCompatible, NameUserPrincipal, buffer, ref size) && size > 1
            ? new string(buffer, 0, (int)size - 1)
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsV1_0S4ULogonRequest
    {
        public int MessageType;
        public uint Flags;
        public UnicodeString UserPrincipalName;
        public UnicodeString DomainName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct TokenSource
    {
        public fixed byte SourceName[8];
        public long SourceIdentifier;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QuotaLimits
    {
        public IntPtr PagedPoolLimit;
        public IntPtr NonPagedPoolLimit;
        public IntPtr MinimumWorkingSetSize;
        public IntPtr MaximumWorkingSetSize;
        public IntPtr PagefileLimit;
        public long TimeLimit;
    }

    [LibraryImport("secur32.dll")]
    private static partial int LsaConnectUntrusted(out IntPtr lsaHandle);

    [LibraryImport("secur32.dll")]
    private static partial int LsaLookupAuthenticationPackage(IntPtr lsaHandle, in LsaString packageName, out uint authenticationPackage);

    [LibraryImport("secur32.dll")]
    private static partial int LsaLogonUser(
        IntPtr lsaHandle,
        in LsaString originName,
        int logonType,
        uint authenticationPackage,
        IntPtr authenticationInformation,
        uint authenticationInformationLength,
        IntPtr localGroups,
        in TokenSource sourceContext,
        out IntPtr profileBuffer,
        out uint profileBufferLength,
        out long logonId,
        out SafeAccessTokenHandle token,
        out QuotaLimits quotas,
        out int subStatus);

    [LibraryImport("secur32.dll")]
    private static partial int LsaDeregisterLogonProcess(IntPtr lsaHandle);

    [LibraryImport("secur32.dll")]
    private static partial int LsaFreeReturnBuffer(IntPtr buffer);

    [LibraryImport("advapi32.dll")]
    private static partial int LsaNtStatusToWinError(int status);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(
        SafeAccessTokenHandle existingToken,
        uint desiredAccess,
        IntPtr tokenAttributes,
        int impersonationLevel,
        int tokenType,
        out SafeAccessTokenHandle newToken);

    [LibraryImport("secur32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateNameW(string accountName, int accountNameFormat, int desiredNameFormat, [Out] char[] translatedName, ref uint size);
}
