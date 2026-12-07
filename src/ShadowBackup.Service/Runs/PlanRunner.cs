using Microsoft.EntityFrameworkCore;

using ShadowBackup.Service.State;

using RunTrigger = ShadowBackup.Contracts.RunTrigger;

namespace ShadowBackup.Service.Runs;

/// <summary>
/// Starts backups of saved plans: at most one run per plan at a time, with at most one coalesced follow-up (ADR 0015).
/// A request while the plan runs becomes the follow-up, which starts when the run ends; every further request until then
/// joins that same follow-up. Runs of different plans are independent, also into the same repository.
/// </summary>
/// <remarks>
/// After a backup that Succeeded (not one that completed with warnings), the plan's retention policy is applied by a Forget run limited to the plan's
/// own snapshots (trigger <see cref="RunTrigger.Retention"/>). The plan counts as running until that forget ended too.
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

    /// <summary>Whether a run of any plan is starting or in progress (its backup or the forget after it).</summary>
    internal bool AnyRunning
    {
        get
        {
            lock (_lock)
            {
                return _plans.Count > 0;
            }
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
            _ = Task.Run(() => FinishAsync(run, handle), CancellationToken.None);
            return handle;
        }
        catch
        {
            // Nothing runs: the follow-up, if any, gets its turn now.
            OnEnded(run.PlanId);
            throw;
        }
    }

    /// <summary>Waits for the plan's backup to end, applies the plan's retention policy if it Succeeded, then lets the follow-up start.</summary>
    private async Task FinishAsync(PlanRun run, RunHandle backup)
    {
        try
        {
            var finished = await backup.Ended.ConfigureAwait(false);
            // Only after a fully successful backup: one with warnings may have missed files an older snapshot still has.
            // Warnings known before it started (a condition it could not honour) say nothing about its files.
            var succeeded = finished.Run.SnapshotId is not null
                && (finished.Run.Status == RunStatusValue.Succeeded
                    || (finished.Run.Status == RunStatusValue.CompletedWithWarnings && finished.Run.WarningCount == run.Warnings.Count));
            if (succeeded && await StartForgetAsync(run).ConfigureAwait(false) is { } forget)
            {
                await forget.Ended.ConfigureAwait(false);
            }
        }
        catch (ServiceStoppingException)
        {
            // The service stops: the next backup of the plan applies the policy.
        }
#pragma warning disable CA1031 // A forget that cannot start is logged; the plan's next backup applies the policy again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogRetentionNotStarted(logger, run.PlanId, ex);
        }
        finally
        {
            OnEnded(run.PlanId);
        }
    }

    /// <summary>
    /// Starts the Forget run that applies the plan's retention policy (as saved now) to the plan's own snapshots only:
    /// those recording the plan's ID and its owner. <see langword="null"/> when the plan or its repository is gone.
    /// </summary>
    private async Task<RunHandle?> StartForgetAsync(PlanRun run)
    {
        PlanRecord? plan;
        RepositoryRegistration? registration = null;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
            plan = await db.Plans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == run.PlanId).ConfigureAwait(false);
            if (plan is not null)
            {
                registration = await db.Repositories.AsNoTracking().SingleOrDefaultAsync(r => r.Id == plan.RepositoryId).ConfigureAwait(false);
            }
        }

        if (plan is null || registration is null)
        {
            return null;
        }

        var forget = new ForgetRequest(plan.Retention)
        {
            Filter = new SnapshotFilter { Plan = plan.Id.ToString("D"), OwnerSid = plan.OwnerSid },
        };
        var start = new RunStart(RunKindValue.Forget, registration, plan.OwnerSid, run.LockWait, RunTrigger.Retention)
        {
            Plan = new SnapshotPlan(plan.Id, plan.Name),
            Priority = run.Priority,
        };
        return await coordinator.StartRunAsync(start, MaintenanceRuns.Forget(forget), CancellationToken.None).ConfigureAwait(false);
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
        return new BackupStart(registration, request, OwnerAccess.OfAccount(plan.OwnerSid), run.LockWait, run.Trigger, run.Priority)
        {
            TriggerDetails = run.TriggerDetails,
            Warnings = run.Warnings,
        };
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The retention policy of plan {PlanId} could not be applied after its backup")]
    private static partial void LogRetentionNotStarted(ILogger logger, Guid planId, Exception exception);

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
/// <param name="Trigger">What asks for it (<see cref="RunTrigger.Manual"/>, or a scheduler trigger).</param>
/// <param name="Priority">Normal for a client's request, background for a scheduled one.</param>
/// <param name="LockWait">How long the run waits for a conflicting repository lock.</param>
internal sealed record PlanRun(Guid PlanId, string Trigger, RunPriority Priority, TimeSpan LockWait)
{
    /// <summary>More about what asks for it, kept in the run's history (<see cref="State.RunRecord.TriggerDetails"/>).</summary>
    public CodedMessage? TriggerDetails { get; init; }

    /// <summary>Warnings known before it starts (a condition it could not honour), recorded first among the run's warnings.</summary>
    public IReadOnlyList<RunWarning> Warnings { get; init; } = [];
}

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
