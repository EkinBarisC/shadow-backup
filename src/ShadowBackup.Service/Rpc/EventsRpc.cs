using Grpc.Core;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Feed;
using ShadowBackup.Service.Plans;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.State;
using ShadowBackup.Service.Updates;
using ShadowBackup.Service.Usage;

namespace ShadowBackup.Service.Rpc;

/// <summary><c>Events</c>: the service-wide event feed, starting from the current state.</summary>
internal sealed partial class EventsRpc(
    StateDbContext db,
    SavedPlans plans,
    PlanInfos planInfos,
    RunCoordinator coordinator,
    ServiceEvents events,
    RepositoryUsageMonitor usage,
    UpdateChecker updates,
    IHostApplicationLifetime lifetime,
    ILogger<EventsRpc> logger) : Contracts.Events.EventsBase
{
    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task Watch(WatchEventsRequest request, IServerStreamWriter<ServiceEvent> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);

        // The stream ends when the service stops, so stopping never waits for watching clients; they reconnect.
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);
        var cancellationToken = watching.Token;

        // Subscribed before the state is read: a change made meanwhile arrives after the initial state, never lost.
        using var subscription = events.Subscribe(caller.OwnerFilter);
        try
        {
            await responseStream.WriteAsync(new ServiceEvent { InitialState = await InitialStateAsync(caller, cancellationToken).ConfigureAwait(false) }, cancellationToken)
                .ConfigureAwait(false);
            LogWatching(logger, caller.Sid.Value);
            await foreach (var serviceEvent in subscription.Events.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await responseStream.WriteAsync(serviceEvent, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client went away, or the service stops.
        }
        catch (FeedOverflowException ex)
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, ex.Message));
        }
    }

    /// <summary>
    /// What the caller may see now: their runs in progress with their latest progress, their plans, every repository, the
    /// update status.
    /// </summary>
    private async Task<EventState> InitialStateAsync(Caller caller, CancellationToken cancellationToken)
    {
        var initial = new EventState();
        foreach (var run in coordinator.Active
            .Where(run => caller.MaySee(run.OwnerSid))
            .OrderBy(run => run.Started.StartedAt))
        {
            var state = new ActiveRunState { Run = RunsRpc.ToInfo(run.Started) };
            if (run.LatestProgress is { } progress)
            {
                state.Progress = ServiceEvents.ProgressOf(run.Id, progress);
            }

            initial.ActiveRuns.Add(state);
        }

        var visible = await plans.Visible(caller).ToListAsync(cancellationToken).ConfigureAwait(false);
        initial.Plans.AddRange(await planInfos.InfosAsync(visible, cancellationToken).ConfigureAwait(false));
        var repositories = await db.Repositories.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        initial.Repositories.AddRange(repositories.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(RepositoriesRpc.ToInfo));
        initial.RepositoryUsage.AddRange(usage.Measured(caller.OwnerFilter));
        initial.UpdateStatus = await updates.StatusAsync(cancellationToken).ConfigureAwait(false);
        return initial;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "{CallerSid} watches the event feed")]
    private static partial void LogWatching(ILogger logger, string callerSid);
}
