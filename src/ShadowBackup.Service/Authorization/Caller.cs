using System.Security.Principal;

using Grpc.Core;

using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Authorization;

/// <summary>
/// The account behind the current call, resolved from the named pipe by <see cref="AuthorizationInterceptor"/>: its SID,
/// its groups and an impersonation token, valid for the duration of the call.
/// </summary>
internal sealed class Caller : IDisposable
{
    private const string UserStateKey = "ShadowBackup.Caller";

    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    public Caller(WindowsIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        Identity = identity;
        Sid = identity.User!;
        Groups = identity.Groups?.OfType<SecurityIdentifier>().ToList() ?? [];

        // IsInRole checks enabled groups only: a standard user's or a non-elevated administrator's token carries
        // Administrators as deny-only, so it does not count.
        IsAdministrator = new WindowsPrincipal(identity).IsInRole(Administrators);
    }

    /// <summary>The caller's token, at impersonation level: run code as the caller with <see cref="WindowsIdentity.RunImpersonatedAsync"/>.</summary>
    public WindowsIdentity Identity { get; }

    public SecurityIdentifier Sid { get; }

    public IReadOnlyList<SecurityIdentifier> Groups { get; }

    public bool IsAdministrator { get; }

    /// <summary>The owner SID whatever the caller lists is limited to: their own, or <see langword="null"/> (everyone's) for an administrator.</summary>
    public string? OwnerFilter => IsAdministrator ? null : Sid.Value;

    /// <summary>
    /// Whether the caller may see what <paramref name="ownerSid"/> owns: their own, or anything for an administrator.
    /// Something without an owner (<see langword="null"/>) is an administrator's only.
    /// </summary>
    public bool MaySee(string? ownerSid) => Passes(OwnerFilter, ownerSid);

    /// <summary>Whether an owner passes an <see cref="OwnerFilter"/>: any owner passes <see langword="null"/> (an administrator's).</summary>
    public static bool Passes(string? ownerFilter, string? ownerSid) =>
        ownerFilter is null || string.Equals(ownerSid, ownerFilter, StringComparison.OrdinalIgnoreCase);

    /// <summary>The caller of the current call.</summary>
    /// <exception cref="InvalidOperationException">The interceptor did not run for this call.</exception>
    public static Caller Of(ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.UserState.TryGetValue(UserStateKey, out var caller)
            ? (Caller)caller
            : throw new InvalidOperationException("The caller was not resolved; is the authorization interceptor registered?");
    }

    internal void AttachTo(ServerCallContext context) => context.UserState[UserStateKey] = this;

    /// <summary>Refuses the call unless the caller owns the resource (<paramref name="ownerSid"/>) or is an administrator.</summary>
    /// <param name="ownerSid">The resource's owner SID.</param>
    /// <param name="resource">The resource, for the message ("repository 'nas'").</param>
    /// <exception cref="RpcException"><see cref="StatusCode.PermissionDenied"/>, logged by the interceptor.</exception>
    public void DemandOwnerOrAdministrator(string ownerSid, string resource)
    {
        if (MaySee(ownerSid))
        {
            return;
        }

        throw new RpcException(new Status(
            StatusCode.PermissionDenied,
            $"Permission denied: {resource} belongs to another account. Only its owner or an administrator may do that."));
    }

    public void Dispose() => Identity.Dispose();

    public override string ToString() => Sid.Value;
}

internal static class OwnedQueries
{
    /// <summary>The records <paramref name="caller"/> may see: their own, or all of them for an administrator.</summary>
    public static IQueryable<T> VisibleTo<T>(this IQueryable<T> records, Caller caller)
        where T : class, IOwned
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.OwnerFilter is { } sid ? records.Where(r => r.OwnerSid == sid) : records;
    }
}
