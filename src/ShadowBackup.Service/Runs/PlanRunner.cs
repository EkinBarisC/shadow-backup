using Microsoft.EntityFrameworkCore;

using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Runs;

/// <summary>
/// Starts backups of saved plans: at most one run per plan at a time, with at most one coalesced follow-up (ADR 0015).
/// A request while the plan runs becomes the follow-up, which starts when the run ends; every further request until then
/// joins that same follow-up. Runs of different plans are independent, also into the same repository.
/// </summary>
/// <remarks>
/// Each run is built from the plan as saved when it starts, so a follow-up backs up the plan as it is by then. The run
/// and its snapshot belong to the plan's owner, whoever asked for it.
/// </remarks>
internal sealed partial class PlanRunner(IServiceScopeFactory scopes, RunCoordinator coordinator, ILogger<PlanRunner> logger)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, PlanSlot> _plans = [];

    /// <summary>
    /// Asks for a run of the plan. <see cref="PlanRunRequest.Run"/> completes with the run that serves it once that run
    /// started: at once when the plan is idle, else when its current run ended (the follow-up).
    /// </summary>
    public PlanRunRequest Request(PlanRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        lock (_lock)
        {
            if (_plans.TryGetValue(run.PlanId, out var slot))
            {
                if (slot.FollowUp is { } followUp)
                {
                    followUp.Join(run);
                    return new PlanRunRequest(followUp.Run.Task, Coalesced: true);
                }

                slot.FollowUp = new FollowUp(run);
                LogCoalesced(logger, run.PlanId, run.Trigger);
                return new PlanRunRequest(slot.FollowUp.Run.Task, Coalesced: true);
            }

            var started = StartLocked(run);
            return new PlanRunRequest(started, Coalesced: false);
        }
    }

    /// <summary>How many requests wait for the plan's follow-up run (0 when none waits).</summary>
    public int FollowUpRequests(Guid planId)
    {
        lock (_lock)
        {
            return _plans.GetValueOrDefault(planId)?.FollowUp?.Requests ?? 0;
        }
    }

    /// <summary>Whether a run of the plan is starting or in progress.</summary>
    public bool IsRunning(Guid planId)
    {
        lock (_lock)
        {
            return _plans.ContainsKey(planId);
        }
    }

    /// <summary>Starts <paramref name="run"/> for a plan that has none; the caller holds the lock.</summary>
    private Task<RunHandle> StartLocked(PlanRun run)
    {
        var slot = new PlanSlot();
        _plans[run.PlanId] = slot;

        // Off the lock: building the run reads the database.
        slot.Current = Task.Run(() => StartAsync(run));
        return slot.Current;
    }

    private async Task<RunHandle> StartAsync(PlanRun run)
    {
        try
        {
            BackupStart start;
            await using (var scope = scopes.CreateAsyncScope())
            {
                start = await BuildStartAsync(scope.ServiceProvider.GetRequiredService<StateDbContext>(), run, CancellationToken.None).ConfigureAwait(false);
            }

            var handle = await coordinator.StartBackupAsync(start, CancellationToken.None).ConfigureAwait(false);
            _ = handle.Ended.ContinueWith(_ => OnEnded(run.PlanId), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return handle;
        }
        catch
        {
            // Nothing runs: the follow-up, if any, gets its turn now.
            OnEnded(run.PlanId);
            throw;
        }
    }

    /// <summary>The plan's run ended (or never started): start its follow-up, if one waits.</summary>
    private void OnEnded(Guid planId)
    {
        lock (_lock)
        {
            if (!_plans.TryGetValue(planId, out var slot))
            {
                return;
            }

            _plans.Remove(planId);
            if (slot.FollowUp is { } followUp)
            {
                followUp.Bind(StartLocked(followUp.Request));
            }
        }
    }

    /// <summary>The backup a run of the plan makes, from the plan as saved now.</summary>
    /// <exception cref="PlanNotRunnableException">The plan was deleted, or its repository is no longer registered.</exception>
    public static async Task<BackupStart> BuildStartAsync(StateDbContext db, PlanRun run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(run);
        var plan = await db.Plans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == run.PlanId, cancellationToken).ConfigureAwait(false)
            ?? throw new PlanNotRunnableException("The plan was deleted before its run started.");
        var registration = await db.Repositories.AsNoTracking().SingleOrDefaultAsync(r => r.Id == plan.RepositoryId, cancellationToken).ConfigureAwait(false)
            ?? throw new PlanNotRunnableException(
                $"The repository of plan '{plan.Name}' is no longer registered with the service. Register it again, or edit the plan to use another repository.");

        var request = new BackupRequest([.. plan.Sources])
        {
            Excludes = [.. plan.Excludes],
            IncludeCloudOnlyFiles = plan.IncludeCloudOnlyFiles,
            Plan = new SnapshotPlan(plan.Id, plan.Name),
            OwnerSid = plan.OwnerSid,
        };
        // It reads only what the owner may read: checked with an S4U token of the owner taken when the run starts, so it
        // works while the owner is logged off (ADR 0008).
        return new BackupStart(registration, request, OwnerAccess.OfAccount(plan.OwnerSid), run.LockWait, run.Trigger, run.Priority);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plan {PlanId} is running; the {Trigger} request runs as its follow-up")]
    private static partial void LogCoalesced(ILogger logger, Guid planId, string trigger);

    private sealed class PlanSlot
    {
        public Task<RunHandle>? Current { get; set; }

        public FollowUp? FollowUp { get; set; }
    }

    /// <summary>The one run a plan makes after its current one, serving every request made meanwhile.</summary>
    private sealed class FollowUp(PlanRun request)
    {
        public TaskCompletionSource<RunHandle> Run { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>What it runs as: the first request's trigger, at normal priority if any request was a client's.</summary>
        public PlanRun Request { get; private set; } = request;

        /// <summary>How many requests it serves.</summary>
        public int Requests { get; private set; } = 1;

        public void Join(PlanRun other)
        {
            Requests++;
            if (other.Priority == RunPriority.Normal)
            {
                Request = Request with { Priority = RunPriority.Normal, LockWait = TimeSpan.FromTicks(Math.Max(Request.LockWait.Ticks, other.LockWait.Ticks)) };
            }
        }

        public void Bind(Task<RunHandle> started) => started.ContinueWith(
            task =>
            {
                if (task.IsCompletedSuccessfully)
                {
                    Run.TrySetResult(task.Result);
                }
                else
                {
                    Run.TrySetException(task.Exception?.InnerExceptions ?? [new OperationCanceledException()]);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}

/// <summary>A request for a run of a saved plan.</summary>
/// <param name="PlanId">The plan.</param>
/// <param name="Trigger">What asks for it (<see cref="RunCoordinator.ManualTrigger"/>, or a scheduler trigger).</param>
/// <param name="Priority">Normal for a client's request, background for a scheduled one.</param>
/// <param name="LockWait">How long the run waits for a conflicting repository lock.</param>
internal sealed record PlanRun(Guid PlanId, string Trigger, RunPriority Priority, TimeSpan LockWait);

/// <summary>What became of a <see cref="PlanRun"/>.</summary>
/// <param name="Run">Completes with the run serving it once it started; faults if it could not start.</param>
/// <param name="Coalesced">Whether the plan was running, so the request became (or joined) its follow-up.</param>
internal sealed record PlanRunRequest(Task<RunHandle> Run, bool Coalesced);

/// <summary>A plan's run cannot start: the plan is gone, or its repository is no longer registered.</summary>
internal sealed class PlanNotRunnableException : Exception
{
    public PlanNotRunnableException()
    {
    }

    public PlanNotRunnableException(string message)
        : base(message)
    {
    }

    public PlanNotRunnableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
