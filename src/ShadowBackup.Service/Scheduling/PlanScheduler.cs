using System.Collections.Concurrent;
using System.Globalization;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Feed;
using ShadowBackup.Service.Plans;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.State;
using ShadowBackup.Service.Updates;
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
/// <para>Each pass also starts the repositories' Maintenance runs that are due (<see cref="MaintenanceScheduler"/>), and
/// the daily Update check when its slot came (<see cref="UpdateChecker"/>).</para>
/// </remarks>
internal sealed partial class PlanScheduler(
    IServiceScopeFactory scopes,
    PlanRunner runner,
    MaintenanceScheduler maintenance,
    RunCoordinator coordinator,
    ISystemEvents system,
    IIdleSource idle,
    PlanWaitingReasons waitingReasons,
    ServiceEvents events,
    UpdateChecker updates,
    TimeProvider time,
    ILogger<PlanScheduler> logger) : IHostedService, IDisposable
{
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
        waitingReasons.Set(plan.Id, PlanWaitingReason.None);
        return schedule;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        system.Raised += OnSystemEvent;
        idle.Changed += OnIdleChanged;
        _loop = Task.Run(() => LoopAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        system.Raised -= OnSystemEvent;
        idle.Changed -= OnIdleChanged;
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

    /// <summary>A tray app connected, reported or went away: runs waiting for idle are looked at again.</summary>
    private void OnIdleChanged(object? sender, EventArgs e) => Wake();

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
        List<PlanRecord> plans;
        Dictionary<Guid, PlanScheduleRecord> schedules;
        Dictionary<Guid, RepositoryRegistration> repositories;

        // One read: a plan and its schedule as of the same moment. Read apart, a pass could see a plan still paused and
        // the schedule a resume just wrote, and save "no next run" over it.
        await using (var read = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            plans = await db.Plans.AsNoTracking().Include(p => p.Triggers).ToListAsync(cancellationToken).ConfigureAwait(false);
            schedules = await db.PlanSchedules.ToDictionaryAsync(s => s.PlanId, cancellationToken).ConfigureAwait(false);
            repositories = await db.Repositories.AsNoTracking().ToDictionaryAsync(r => r.Id, cancellationToken).ConfigureAwait(false);
            await read.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        var before = plans.ToDictionary(p => p.Id, p => SeenOf(p.Id, schedules.GetValueOrDefault(p.Id)));
        foreach (var plan in plans)
        {
            var repository = repositories.GetValueOrDefault(plan.RepositoryId);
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
                waitingReasons.Set(plan.Id, PlanWaitingReason.None);
                continue;
            }

            // After the clock was set back far, the schedule counts from now, by the new clock.
            schedule.LastDueAt = TriggerSchedule.CountFrom(plan.Triggers, schedule.LastDueAt, now, zone);
            var next = TriggerSchedule.NextDue(plan.Triggers, schedule.LastDueAt, now, zone);
            var trigger = catchUp ? RunTrigger.CatchUp : RunTrigger.Schedule;
            DateTimeOffset? lookAgainAt = null;
            if (next <= now)
            {
                schedule.LastDueAt = now;
                next = TriggerSchedule.NextDue(plan.Triggers, now, now, zone);
                lookAgainAt = await RunOrHoldAsync(db, plan, repository, schedule, trigger, cancellationToken).ConfigureAwait(false);
            }
            else if (connected.Contains(plan.RepositoryId) && plan.Triggers.Any(t => t.Kind == TriggerKindValue.DriveConnect))
            {
                lookAgainAt = await RunOrHoldAsync(db, plan, repository, schedule, RunTrigger.DriveConnect, cancellationToken).ConfigureAwait(false);
            }
            else if (schedule.WaitingSince is not null)
            {
                if (HeldBack(plan, repository) is { } holding)
                {
                    // Still held back, perhaps by another condition now (or seen for the first time since the service started).
                    waitingReasons.Set(plan.Id, holding.Waiting);
                }
                else
                {
                    lookAgainAt = await RunOrHoldAsync(db, plan, repository, schedule, RunTrigger.Schedule, cancellationToken).ConfigureAwait(false);
                }
            }

            schedule.NextDueAt = next;
            if (next < wakeAt)
            {
                wakeAt = next.Value;
            }

            if (lookAgainAt < wakeAt)
            {
                wakeAt = lookAgainAt.Value;
            }
        }

        if (await maintenance.PassAsync(db, now, catchUp, cancellationToken).ConfigureAwait(false) is { } maintenanceDue && maintenanceDue < wakeAt)
        {
            wakeAt = maintenanceDue;
        }

        if (updates.StartIfDue(now) is var updateDue && updateDue < wakeAt)
        {
            wakeAt = updateDue;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await PublishChangesAsync(plans, before, schedules).ConfigureAwait(false);
        return wakeAt - now;
    }

    /// <summary>What clients see of a plan's schedule, to tell whether a pass changed it.</summary>
    private record struct Seen(DateTimeOffset? NextDueAt, bool Waiting, PlanWaitingReason Reason);

    private Seen SeenOf(Guid planId, PlanScheduleRecord? schedule) =>
        new(schedule?.NextDueAt, schedule?.WaitingSince is not null, waitingReasons.Of(planId));

    /// <summary>Tells the clients watching about each plan whose next run or waiting state the pass changed.</summary>
    private async Task PublishChangesAsync(List<PlanRecord> plans, Dictionary<Guid, Seen> before, Dictionary<Guid, PlanScheduleRecord> schedules)
    {
        foreach (var plan in plans)
        {
            var was = before[plan.Id];
            var now = SeenOf(plan.Id, schedules.GetValueOrDefault(plan.Id));
            if (now.Waiting != was.Waiting || now.Reason != was.Reason)
            {
                await events.PlanChangedAsync(plan.Id, PlanChange.WaitingChanged).ConfigureAwait(false);
            }
            else if (now.NextDueAt != was.NextDueAt)
            {
                await events.PlanChangedAsync(plan.Id, PlanChange.Changed).ConfigureAwait(false);
            }
        }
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
    /// in which case it is recorded once as Skipped and waits for the condition to clear, or it waits for its owner to
    /// be idle (<see cref="WaitForIdle"/>). Returns when to look at a run waiting for idle again; <see langword="null"/>
    /// when none waits for idle.
    /// </summary>
    private async Task<DateTimeOffset?> RunOrHoldAsync(
        StateDbContext db, PlanRecord plan, RepositoryRegistration? repository, PlanScheduleRecord schedule, string trigger, CancellationToken cancellationToken)
    {
        var request = new PlanRun(plan.Id, trigger, RunPriority.Background, ScheduledLockWait);
        if (HeldBack(plan, repository) is { } holding)
        {
            var reason = holding.Reason;
            waitingReasons.Set(plan.Id, holding.Waiting);
            if (schedule.WaitingSince is null)
            {
                schedule.WaitingSince = time.GetUtcNow();
                schedule.LastOutcome = $"skipped: {reason.Text}";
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

            return null;
        }

        switch (WaitForIdle(plan, schedule, trigger))
        {
            case IdleWait.Waiting waiting:
                if (waitingReasons.Of(plan.Id) != PlanWaitingReason.Idle)
                {
                    schedule.LastOutcome = "waiting for idle";
                }

                schedule.WaitingSince = waiting.Since;
                waitingReasons.Set(plan.Id, PlanWaitingReason.Idle);
                return waiting.LookAgainAt;
            case IdleWait.NoReporter:
                request = request with { Warnings = [new RunWarning(null, Contracts.ServiceMessageCodes.NoIdleReporter, NoIdleReporterWarning)] };
                break;
            case IdleWait.WaitedLongest waited:
                request = request with
                {
                    TriggerDetails = new CodedMessage(
                        $"Started without waiting longer for the owner to be idle: it waited {MinutesText(waited.For)}, the longest the plan allows.",
                        Contracts.ServiceMessageCodes.WaitedForIdleLongest,
                        ((long)Math.Round(waited.For.TotalMinutes)).ToString(CultureInfo.InvariantCulture)),
                };
                break;
        }

        schedule.WaitingSince = null;
        waitingReasons.Set(plan.Id, PlanWaitingReason.None);
        var requested = runner.Request(request);
        if (requested.Coalesced)
        {
            schedule.LastOutcome = "coalesced into a follow-up run";
            _ = requested.Run.ContinueWith(
                started => LogNotRunnable(logger, plan.Id, plan.Name, started.Exception!.GetBaseException().Message),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            return null;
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

        return null;
    }

    /// <summary>The warning a run of a plan waiting for idle records when it starts because no tray app reports for its owner.</summary>
    internal const string NoIdleReporterWarning =
        "The plan waits until you are idle, but no tray app reported for your account (for example, you were signed out), so the run started without waiting.";

    /// <summary>
    /// Whether a due run of <paramref name="plan"/> waits for its owner to be idle (ADR 0020): it waits until every
    /// session where a tray app reports for the owner has been idle for the plan's idle time, at most the plan's longest
    /// wait from when it came due. With no session reporting it does not wait. Drive-connect runs never wait: the owner
    /// just connected the disk to back up to it.
    /// </summary>
    private IdleWait? WaitForIdle(PlanRecord plan, PlanScheduleRecord schedule, string trigger)
    {
        if (!plan.WaitForIdle || trigger == RunTrigger.DriveConnect)
        {
            return null;
        }

        var sessions = idle.IdleTimes(plan.OwnerSid);
        if (sessions.Count == 0)
        {
            return new IdleWait.NoReporter();
        }

        var needed = TimeSpan.FromMinutes(plan.IdleMinutes);
        var idleFor = sessions.Min();
        if (idleFor >= needed)
        {
            return null;
        }

        var now = time.GetUtcNow();
        var since = schedule.WaitingSince ?? now;
        var longest = since + TimeSpan.FromMinutes(plan.IdleMaxWaitMinutes);
        if (now >= longest)
        {
            return new IdleWait.WaitedLongest(now - since);
        }

        // Without a report meanwhile, the least idle session reaches the idle time then.
        var idleAt = now + (needed - idleFor);
        return new IdleWait.Waiting(since, idleAt < longest ? idleAt : longest);
    }

    private static string MinutesText(TimeSpan duration)
    {
        var minutes = (long)Math.Round(duration.TotalMinutes);
        return minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60} min";
    }

    /// <summary>What waiting for idle makes of a due run (none: it starts).</summary>
    private abstract record IdleWait
    {
        /// <summary>It waits, since <paramref name="Since"/>; the scheduler looks at it again at <paramref name="LookAgainAt"/> at the latest.</summary>
        public sealed record Waiting(DateTimeOffset Since, DateTimeOffset LookAgainAt) : IdleWait;

        /// <summary>No session of the owner reports: it starts at once, with a warning.</summary>
        public sealed record NoReporter : IdleWait;

        /// <summary>It waited as long as the plan allows: it starts anyway.</summary>
        public sealed record WaitedLongest(TimeSpan For) : IdleWait;
    }

    /// <summary>Why a condition holds back a scheduled run of <paramref name="plan"/> now; <see langword="null"/> when none does.</summary>
    /// <remarks>
    /// "Not on a metered connection" applies to cloud destinations only. There are none before M5 (Azure Blob), so it
    /// never holds a run back yet. "Wait for idle" is no hold: such a run waits without being recorded as Skipped (<see cref="WaitForIdle"/>). A local or external destination whose
    /// disk (recognized by its volume) is not connected holds back every scheduled run until the disk arrives.
    /// </remarks>
    private Holding? HeldBack(PlanRecord plan, RepositoryRegistration? repository)
    {
        if (plan.NotOnBattery && system.OnBattery)
        {
            return new Holding(
                PlanWaitingReason.Battery,
                new CodedMessage(
                    "The PC is running on battery and the plan runs only on AC power. It runs when the PC is plugged in.",
                    Contracts.ServiceMessageCodes.PlanOnBattery));
        }

        if (repository is { DestinationKind: not State.DestinationKind.Smb, VolumeId: { } volume }
            && new VolumeLocation(volume, repository.PathOnVolume ?? string.Empty).CurrentPath() is null)
        {
            return new Holding(
                PlanWaitingReason.DriveNotConnected,
                new CodedMessage(
                    $"The disk of repository '{repository.Name}' is not connected. The plan runs when it is connected.",
                    Contracts.ServiceMessageCodes.DriveNotConnected,
                    repository.Name));
        }

        return null;
    }

    /// <summary>A condition holding back a scheduled run: what clients show, and the reason recorded in history.</summary>
    private sealed record Holding(PlanWaitingReason Waiting, CodedMessage Reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "System event {Kind} (on battery: {OnBattery})")]
    private static partial void LogSystemEvent(ILogger logger, SystemEventKind kind, bool onBattery);

    [LoggerMessage(Level = LogLevel.Information, Message = "Volume {VolumeId} arrived")]
    private static partial void LogVolumeArrived(ILogger logger, Guid volumeId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A scheduler pass failed; trying again in a minute")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "A scheduled run of plan {PlanId} ({PlanName}) could not start: {Reason}")]
    private static partial void LogNotRunnable(ILogger logger, Guid planId, string planName, string reason);
}
