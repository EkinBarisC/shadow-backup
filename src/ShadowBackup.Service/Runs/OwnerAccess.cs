using System.Security.Principal;

using ShadowBackup.Service.Authorization;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Runs;

/// <summary>
/// What a backup run may read for the account it runs for (ADR 0008, run-time owner checks). The service itself can
/// read everything (LocalSystem with SeBackupPrivilege), so for a standard user every entry is checked with a token of
/// that user (<see cref="ReadAccess.Gate"/>); an administrator's backup is not checked.
/// </summary>
internal abstract class OwnerAccess
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private OwnerAccess()
    {
    }

    /// <summary>Reads everything the service can: an administrator's backup.</summary>
    public static OwnerAccess Unrestricted { get; } = new UnrestrictedAccess();

    /// <summary>
    /// For a backup a client asked for: as the caller may read, checked with a copy of the caller's own token taken
    /// now (the call's token is gone once the call ends). An administrator caller (elevated) is not checked.
    /// </summary>
    public static OwnerAccess OfCaller(Caller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.IsAdministrator ? Unrestricted : new TokenAccess(IdentificationToken.Copy(caller.Identity.AccessToken));
    }

    /// <summary>
    /// For a plan's backup: as the plan's owner may read, checked with an S4U token of the owner obtained when the run
    /// starts, so it works while the owner is logged off. An owner whose account is in Administrators is not checked.
    /// </summary>
    public static OwnerAccess OfAccount(string ownerSid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerSid);
        return new AccountAccess(new SecurityIdentifier(ownerSid));
    }

    /// <summary>
    /// The token to check every entry with, owned by the caller (dispose it when the run ends); <see langword="null"/>
    /// when the run is not checked.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">No token can be had for the account (it was deleted or disabled):
    /// the run must fail rather than read unchecked.</exception>
    public abstract WindowsIdentity? Acquire();

    private sealed class UnrestrictedAccess : OwnerAccess
    {
        public override WindowsIdentity? Acquire() => null;
    }

    private sealed class TokenAccess(WindowsIdentity token) : OwnerAccess
    {
        private WindowsIdentity? _token = token;

        public override WindowsIdentity? Acquire() =>
            Interlocked.Exchange(ref _token, null) ?? throw new InvalidOperationException("The caller's token was already handed to a run.");
    }

    private sealed class AccountAccess(SecurityIdentifier owner) : OwnerAccess
    {
        public override WindowsIdentity? Acquire()
        {
            var token = IdentificationToken.OfAccount(owner);
            if (new WindowsPrincipal(token).IsInRole(Administrators))
            {
                token.Dispose();
                return null;
            }

            return token;
        }
    }
}
