using System.Security.Principal;

using Grpc.Core;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.State;
using ShadowBackup.Windows;

using ShadowBackup.Service.Rpc;

namespace ShadowBackup.Service.Plans;

/// <summary>
/// The plans saved in the service, as a caller sees them: their own, or every plan for an administrator (ADR 0008).
/// </summary>
internal sealed class SavedPlans(StateDbContext db)
{
    /// <summary>The plans <paramref name="caller"/> may see, with their triggers, untracked.</summary>
    public IQueryable<PlanRecord> Visible(Caller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return db.Plans.Include(p => p.Triggers).AsNoTracking().VisibleTo(caller);
    }

    /// <summary>
    /// The plan <paramref name="nameOrId"/> names, tracked, with its triggers: a full ID (refused unless the caller owns
    /// it or is an administrator), a name (the caller's own plan of that name first), or a unique start of an ID.
    /// </summary>
    /// <exception cref="RpcException">NotFound, PermissionDenied, or InvalidArgument when the name is ambiguous.</exception>
    public async Task<PlanRecord> FindAsync(string nameOrId, Caller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nameOrId);
        ArgumentNullException.ThrowIfNull(caller);
        var text = nameOrId.Trim();
        if (text.Length == 0)
        {
            throw Invalid("Give a plan's name or ID.");
        }

        var plans = db.Plans.Include(p => p.Triggers);
        if (Guid.TryParse(text, out var id))
        {
            var byId = await plans.SingleOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false) ?? throw NoSuchPlan(text);
            caller.DemandOwnerOrAdministrator(byId.OwnerSid, OwnedResource.Plan, byId.Name);
            return byId;
        }

        var sid = caller.Sid.Value;
        var visible = plans.VisibleTo(caller);
        var named = await visible.Where(p => p.Name == text).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (named.Find(p => p.OwnerSid == sid) is { } own)
        {
            return own;
        }

        switch (named.Count)
        {
            case 1:
                return named[0];
            case > 1:
                throw Invalid($"More than one account has a plan named '{text}'; give its ID.");
        }

        var ids = await visible.Select(p => p.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var matches = ids.Where(candidate => candidate.ToString("D").StartsWith(text, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return matches.Count switch
        {
            1 => await plans.SingleAsync(p => p.Id == matches[0], cancellationToken).ConfigureAwait(false),
            0 => throw NoSuchPlan(text),
            _ => throw Invalid($"'{text}' matches more than one plan; give more of its ID."),
        };
    }

    /// <summary>
    /// Checks that <paramref name="caller"/> can read every source, refusing the plan with every source that fails
    /// named. A standard user's sources are checked as the user (impersonated, then <c>AccessCheck</c> with their
    /// token), so the LocalSystem service never takes on a source the user could not read (ADR 0008). An administrator's
    /// sources need only exist.
    /// </summary>
    /// <exception cref="RpcException">InvalidArgument naming each source that does not exist or cannot be read.</exception>
    public static void DemandReadableSources(IReadOnlyList<string> sources, Caller caller)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(caller);
        var missing = new List<string>();
        var unreadable = new List<string>();
        if (caller.IsAdministrator)
        {
            missing.AddRange(sources.Where(source => !Exists(source)));
        }
        else
        {
            // Impersonated, so a source the user cannot even reach looks missing, as it would to them.
            WindowsIdentity.RunImpersonated(caller.Identity.AccessToken, () =>
            {
                foreach (var source in sources)
                {
                    if (!Exists(source))
                    {
                        missing.Add(source);
                    }
                    else if (!ReadAccess.IsGranted(caller.Identity.AccessToken, source))
                    {
                        unreadable.Add(source);
                    }
                }
            });
        }

        if (missing.Count == 0 && unreadable.Count == 0)
        {
            return;
        }

        var problems = new List<string>();
        if (unreadable.Count > 0)
        {
            problems.Add($"Your account cannot read {Join(unreadable)}.");
        }

        if (missing.Count > 0)
        {
            problems.Add($"No folder or file exists at {Join(missing)}.");
        }

        // Each source's own error too, for a client to show beside it.
        var violations = unreadable
            .Select(source => Rpc.Refusals.Violation(Contracts.PlanFields.Sources, $"Your account cannot read '{source}'.", Contracts.ServiceMessageCodes.SourceNotReadable, source, source))
            .Concat(missing.Select(source =>
                Rpc.Refusals.Violation(Contracts.PlanFields.Sources, $"No folder or file exists at '{source}'.", Contracts.ServiceMessageCodes.SourceMissing, source, source)));
        throw Contracts.FieldViolationTrailer.Refusal(StatusCode.InvalidArgument, $"The plan was not saved. {string.Join(' ', problems)}", [.. violations])
            .WithCode(Contracts.ServiceMessageCodes.PlanSourcesInvalid);
    }

    private static bool Exists(string path) => Directory.Exists(path) || File.Exists(path);

    private static string Join(List<string> paths) => string.Join(", ", paths.Select(path => $"'{path}'"));

    private static RpcException NoSuchPlan(string plan) => new(new Status(StatusCode.NotFound, $"No plan '{plan}' is saved in the service."));

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));
}
