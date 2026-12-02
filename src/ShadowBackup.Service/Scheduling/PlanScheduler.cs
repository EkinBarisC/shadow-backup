using System.Collections.Concurrent;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Service.Runs;
using ShadowBackup.Service.State;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Scheduling;

/// <summary>
/// Runs plans on their triggers (ADR 0015). Each pass reads every plan and its trigger state, starts the runs that are
/// due (through <see cref="PlanRunner"/>, so a run due while the plan runs becomes its one follow-up), records runs a
/// condition holds back as Skipped, starts those once the condition clears, and sleeps until the next due time.
/// </summary>
/// <remarks>
/// <para>
/// Passes run at startup and after a resume from sleep (catch-up: a plan due meanwhile gets exactly one run), when the
/// power source changes, when a volume arrives (drive-connect triggers), when a plan's schedule changes, and at the next
/// due time. The wall clock is also re-read at
/// least every <see cref="MaxSleep"/>, so a clock change is noticed even though timers do not follow it.
/// </para>
/// <para>Scheduled runs use background priority; the time rule itself is <see cref="TriggerSchedule"/>.</para>
/// <para>Each pass also starts the repositories' Maintenance runs that are due (<see cref="MaintenanceScheduler"/>).</para>
/// </remarks>
internal sealed partial class PlanScheduler(
    IServiceScopeFactory scopes,
    PlanRunner runner,
    MaintenanceScheduler maintenance,
    RunCoordinator coordinator,
    ISystemEvents system,
    TimeProvider time,
    ILogger<PlanScheduler> logger) : IHostedService, IDisposable
{
    /// <summary>What <see cref="RunRecord.Trigger"/> says for a run a plan's trigger started on time.</summary>
    public const string ScheduleTrigger = "schedule";

    /// <summary>What <see cref="RunRecord.Trigger"/> says for a run that came due while the PC was off or asleep.</summary>
    public const string CatchUpTrigger = "catch-up";

    /// <summary>What <see cref="RunRecord.Trigger"/> says for a run its destination's disk being connected started.</summary>
    public const string DriveConnectTrigger = "drive-connect";

    /// <summary>The longest the scheduler sleeps before reading the wall clock again.</summary>
    public static readonly TimeSpan MaxSleep = TimeSpan.FromMinutes(15);

    /// <summary>How long a scheduled run waits for a conflicting repository lock (a prune holds an exclusive one).</summary>
    public static readonly TimeSpan ScheduledLockWait = TimeSpan.FromMinutes(30);

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentQueue<Guid> _arrivedVolumes = new();
    private Task? _loop;
    private int _catchUp = 1;
    private long _parked;

    /// <summary>How many passes ended with the scheduler asleep; tests wait for it to move.</summary>
    internal long Parked => Interlocked.Read(ref _parked);

    /// <summary>Makes the scheduler run a pass now, for example because a plan's schedule changed.</summary>
    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A pass is already requested.
        }
    }

    /// <summary>
    /// Starts the plan's schedule afresh from now (its triggers were saved or it was resumed): the next run is the next
    /// time its triggers name, and a run waiting for its conditions is dropped. Saved with <paramref name="db"/>'s next save.
    /// </summary>
    public async Task<PlanScheduleRecord> ResetAsync(StateDbContext db, PlanRecord plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(plan);
        var schedule = await db.PlanSchedules.FindAsync([plan.Id], cancellationToken).ConfigureAwait(false);
        if (schedule is null)
        {
            schedule = new PlanScheduleRecord { PlanId = plan.Id };
            db.PlanSchedules.Add(schedule);
        }

        var now = time.GetUtcNow();
        schedule.LastDueAt = now;
        schedule.WaitingSince = null;
        schedule.NextDueAt = plan.Paused ? null : TriggerSchedule.NextDue(plan.Triggers, now, now, time.LocalTimeZone);
        return schedule;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        system.Raised += OnSystemEvent;
        _loop = Task.Run(() => LoopAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        system.Raised -= OnSystemEvent;
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _stopping.Dispose();
        _wake.Dispose();
    }

    private void OnSystemEvent(object? sender, SystemEventArgs e)
    {
        if (e.Kind == SystemEventKind.VolumeArrived)
        {
            if (e.VolumeId is { } volume)
            {
                LogVolumeArrived(logger, volume);
                _arrivedVolumes.Enqueue(volume);
                Wake();
            }

            return;
        }

        LogSystemEvent(logger, e.Kind, system.OnBattery);
        switch (e.Kind)
        {
            case SystemEventKind.Resumed:
                Interlocked.Exchange(ref _catchUp, 1);
                Wake();
                break;
            case SystemEventKind.PowerSourceChanged:
                Wake();
                break;
        }
    }

    private async Task LoopAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            TimeSpan sleep;
            try
            {
                sleep = await PassAsync(catchUp: Interlocked.Exchange(ref _catchUp, 0) == 1, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // The scheduler keeps going: the next pass tries again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogPassFailed(logger, ex);
                sleep = TimeSpan.FromMinutes(1);
            }

            using var wakeOrDue = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var due = Task.Delay(sleep, time, wakeOrDue.Token);
            var woken = _wake.WaitAsync(wakeOrDue.Token);
            Interlocked.Increment(ref _parked);
            await Task.WhenAny(due, woken).ConfigureAwait(false);
            await wakeOrDue.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>One pass over every plan and every repository's maintenance; returns how long to sleep until the next one.</summary>
    private async Task<TimeSpan> PassAsync(bool catchUp, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var zone = time.LocalTimeZone;
        var wakeAt = now + MaxSleep;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
        var connected = await ConnectedRepositoriesAsync(db, cancellationToken).ConfigureAwait(false);
        var plans = await db.Plans.AsNoTracking().Include(p => p.Triggers).ToListAsync(cancellationToken).ConfigureAwait(false);
        var schedules = await db.PlanSchedules.ToDictionaryAsync(s => s.PlanId, cancellationToken).ConfigureAwait(false);
        foreach (var plan in plans)
        {
            if (!schedules.TryGetValue(plan.Id, out var schedule))
            {
                // A plan the scheduler has not seen yet counts from now.
                schedule = new PlanScheduleRecord { PlanId = plan.Id, LastDueAt = now };
                db.PlanSchedules.Add(schedule);
            }

            if (plan.Paused)
            {
                schedule.NextDueAt = null;
                schedule.WaitingSince = null;
                continue;
            }

            // After the clock was set back far, the schedule counts from now, by the new clock.
            schedule.LastDueAt = TriggerSchedule.CountFrom(plan.Triggers, schedule.LastDueAt, now, zone);
            var next = TriggerSchedule.NextDue(plan.Triggers, schedule.LastDueAt, now, zone);
            var trigger = catchUp ? CatchUpTrigger : ScheduleTrigger;
            if (next <= now)
            {
                schedule.LastDueAt = now;
                next = TriggerSchedule.NextDue(plan.Triggers, now, now, zone);
                await RunOrHoldAsync(db, plan, schedule, trigger, cancellationToken).ConfigureAwait(false);
            }
            else if (connected.Contains(plan.RepositoryId) && plan.Triggers.Any(t => t.Kind == TriggerKindValue.DriveConnect))
            {
                await RunOrHoldAsync(db, plan, schedule, DriveConnectTrigger, cancellationToken).ConfigureAwait(false);
            }
            else if (schedule.WaitingSince is not null && HeldBack(plan) is null)
            {
                await RunOrHoldAsync(db, plan, schedule, ScheduleTrigger, cancellationToken).ConfigureAwait(false);
            }

            schedule.NextDueAt = next;
            if (next < wakeAt)
            {
                wakeAt = next.Value;
            }
        }

        if (await maintenance.PassAsync(db, now, catchUp, cancellationToken).ConfigureAwait(false) is { } maintenanceDue && maintenanceDue < wakeAt)
        {
            wakeAt = maintenanceDue;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return wakeAt - now;
    }

    /// <summary>
    /// The registered repositories on the volumes that arrived since the last pass (whatever drive letter they got), whose
    /// plans' drive-connect triggers fire in this pass.
    /// </summary>
    private async Task<HashSet<Guid>> ConnectedRepositoriesAsync(StateDbContext db, CancellationToken cancellationToken)
    {
        var arrived = new List<Guid?>();
        while (_arrivedVolumes.TryDequeue(out var volume))
        {
            arrived.Add(volume);
        }

        if (arrived.Count == 0)
        {
            return [];
        }

        var repositories = await db.Repositories.AsNoTracking()
            .Where(r => arrived.Contains(r.VolumeId))
            .Select(r => r.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return [.. repositories];
    }

    /// <summary>
    /// A run of the plan is due: start it (or make it the running plan's follow-up), unless a condition holds it back,
    /// in which case it is recorded once as Skipped and waits for the condition to clear.
    /// </summary>
    private async Task RunOrHoldAsync(StateDbContext db, PlanRecord plan, PlanScheduleRecord schedule, string trigger, CancellationToken cancellationToken)
    {
        var request = new PlanRun(plan.Id, trigger, RunPriority.Background, ScheduledLockWait);
        if (HeldBack(plan) is { } reason)
        {
            if (schedule.WaitingSince is null)
            {
                schedule.WaitingSince = time.GetUtcNow();
                schedule.LastOutcome = $"skipped: {reason}";
                try
                {
                    var start = await PlanRunner.BuildStartAsync(db, request, cancellationToken).ConfigureAwait(false);
                    await coordinator.RecordSkippedAsync(start, reason, cancellationToken).ConfigureAwait(false);
                }
                catch (PlanNotRunnableException ex)
                {
                    LogNotRunnable(logger, plan.Id, plan.Name, ex.Message);
                }
            }

            return;
        }

        schedule.WaitingSince = null;
        var requested = runner.Request(request);
        if (requested.Coalesced)
        {
            schedule.LastOutcome = "coalesced into a follow-up run";
            _ = requested.Run.ContinueWith(
                started => LogNotRunnable(logger, plan.Id, plan.Name, started.Exception!.GetBaseException().Message),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            return;
        }

        // The run is recorded (and its start time taken) before the pass goes on.
        try
        {
            await requested.Run.WaitAsync(cancellationToken).ConfigureAwait(false);
            schedule.LastOutcome = "started";
        }
        catch (Exception ex) when (ex is PlanNotRunnableException or ServiceStoppingException)
        {
            schedule.LastOutcome = $"not started: {ex.Message}";
            LogNotRunnable(logger, plan.Id, plan.Name, ex.Message);
        }
    }

    /// <summary>Why a condition holds back a scheduled run of <paramref name="plan"/> now; <see langword="null"/> when none does.</summary>
    /// <remarks>
    /// "Not on a metered connection" applies to cloud destinations only. There are none before M5 (Azure Blob), so it
    /// never holds a run back yet. "Wait for idle" is deferred to M3 (ADR 0020).
    /// </remarks>
    private string? HeldBack(PlanRecord plan) =>
        plan.NotOnBattery && system.OnBattery
            ? "The PC is running on battery and the plan runs only on AC power. It runs when the PC is plugged in."
            : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "System event {Kind} (on battery: {OnBattery})")]
    private static partial void LogSystemEvent(ILogger logger, SystemEventKind kind, bool onBattery);

    [LoggerMessage(Level = LogLevel.Information, Message = "Volume {VolumeId} arrived")]
    private static partial void LogVolumeArrived(ILogger logger, Guid volumeId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A scheduler pass failed; trying again in a minute")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "A scheduled run of plan {PlanId} ({PlanName}) could not start: {Reason}")]
    private static partial void LogNotRunnable(ILogger logger, Guid planId, string planName, string reason);
}
