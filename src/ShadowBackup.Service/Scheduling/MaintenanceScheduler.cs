using System.Collections.Concurrent;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Service.Runs;
using ShadowBackup.Service.State;
using ShadowBackup.Windows;

using RunTrigger = ShadowBackup.Contracts.RunTrigger;

namespace ShadowBackup.Service.Scheduling;

/// <summary>
/// Starts each repository's Maintenance runs on its maintenance schedule (ADR 0015): prune, structural verify and data
/// verify, each when its interval has passed since the last one came due. It is a step of every
/// <see cref="PlanScheduler"/> pass, so it shares the scheduler's catch-up after boot and resume, its wake-ups and its
/// conditions; maintenance runs at background priority.
/// </summary>
/// <remarks>
/// <para>
/// Maintenance due together runs one run after the other, prune first, so the verify checks the pruned repository. A
/// data verify includes the structural checks, so it replaces a structural verify due at the same time. While a
/// repository's maintenance runs, nothing more is started for it; what comes due meanwhile starts on a later pass.
/// </para>
/// <para>
/// The runs belong to the account that registered the repository, so it (and every administrator) sees them in run
/// history. A verify that finds damage writes a critical event, which reaches the Windows Event Log.
/// </para>
/// </remarks>
internal sealed partial class MaintenanceScheduler(RunCoordinator coordinator, ISystemEvents system, ILogger<MaintenanceScheduler> logger)
{
    private readonly ConcurrentDictionary<Guid, byte> _running = new();

    /// <summary>What one maintenance run does.</summary>
    private enum Work
    {
        Prune,
        Verify,
        DataVerify,
    }

    /// <summary>The repository's schedule: the stored one, else the defaults counting from its registration (added to <paramref name="db"/>).</summary>
    public static async Task<MaintenanceScheduleRecord> GetOrAddAsync(StateDbContext db, RepositoryRegistration repository, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(repository);
        var schedule = await db.MaintenanceSchedules.FindAsync([repository.Id], cancellationToken).ConfigureAwait(false);
        if (schedule is null)
        {
            schedule = Default(repository);
            db.MaintenanceSchedules.Add(schedule);
        }

        return schedule;
    }

    /// <summary>The default schedule (weekly prune, weekly structural verify, 5% data verify every 30 days), counting from the registration.</summary>
    public static MaintenanceScheduleRecord Default(RepositoryRegistration repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        return new MaintenanceScheduleRecord
        {
            RepositoryId = repository.Id,
            LastPruneAt = repository.AddedAt,
            LastVerifyAt = repository.AddedAt,
            LastDataVerifyAt = repository.AddedAt,
        };
    }

    /// <summary>When a prune comes due next; <see langword="null"/> for never.</summary>
    public static DateTimeOffset? NextPrune(MaintenanceScheduleRecord schedule) => After(schedule.LastPruneAt, schedule.PruneEveryDays);

    /// <summary>When a structural verify comes due next; <see langword="null"/> for never.</summary>
    public static DateTimeOffset? NextVerify(MaintenanceScheduleRecord schedule) => After(schedule.LastVerifyAt, schedule.VerifyEveryDays);

    /// <summary>When a data verify comes due next; <see langword="null"/> for never.</summary>
    public static DateTimeOffset? NextDataVerify(MaintenanceScheduleRecord schedule) => After(schedule.LastDataVerifyAt, schedule.DataVerifyEveryDays);

    /// <summary>Whether the repository's maintenance is running now.</summary>
    public bool IsRunning(Guid repositoryId) => _running.ContainsKey(repositoryId);

    /// <summary>Whether any repository's maintenance is running now.</summary>
    internal bool AnyRunning => !_running.IsEmpty;

    /// <summary>Why a condition holds back the repository's maintenance now; <see langword="null"/> when none does.</summary>
    public CodedMessage? HeldBack(MaintenanceScheduleRecord schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return schedule.NotOnBattery && system.OnBattery
            ? new CodedMessage(
                "The PC is running on battery and maintenance runs only on AC power. It runs when the PC is plugged in.",
                Contracts.ServiceMessageCodes.MaintenanceOnBattery)
            : null;
    }

    /// <summary>
    /// One pass over every registered repository at <paramref name="now"/>: starts the maintenance that is due (or records
    /// it Skipped once while a condition holds it back). Changes are saved with <paramref name="db"/>'s next save.
    /// Returns when maintenance comes due next, if ever.
    /// </summary>
    public async Task<DateTimeOffset?> PassAsync(StateDbContext db, DateTimeOffset now, bool catchUp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var repositories = await db.Repositories.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var schedules = await db.MaintenanceSchedules.ToDictionaryAsync(s => s.RepositoryId, cancellationToken).ConfigureAwait(false);
        DateTimeOffset? wakeAt = null;
        foreach (var repository in repositories)
        {
            if (!schedules.TryGetValue(repository.Id, out var schedule))
            {
                schedule = Default(repository);
                db.MaintenanceSchedules.Add(schedule);
            }

            // After the clock was set back, the intervals count from now, by the new clock.
            schedule.LastPruneAt = Min(schedule.LastPruneAt, now);
            schedule.LastVerifyAt = Min(schedule.LastVerifyAt, now);
            schedule.LastDataVerifyAt = Min(schedule.LastDataVerifyAt, now);

            if (!IsRunning(repository.Id) && Due(schedule, now) is { Count: > 0 } due)
            {
                await RunOrHoldAsync(repository, schedule, due, catchUp ? RunTrigger.CatchUp : RunTrigger.Schedule, now, cancellationToken)
                    .ConfigureAwait(false);
            }

            foreach (var next in new[] { NextPrune(schedule), NextVerify(schedule), NextDataVerify(schedule) })
            {
                if (next > now && (wakeAt is null || next < wakeAt))
                {
                    wakeAt = next;
                }
            }
        }

        return wakeAt;
    }

    /// <summary>Starts the due maintenance one run after the other, unless a condition holds it back.</summary>
    private async Task RunOrHoldAsync(
        RepositoryRegistration repository, MaintenanceScheduleRecord schedule, List<Work> due, string trigger, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (HeldBack(schedule) is { } reason)
        {
            // Recorded once; the maintenance stays due and runs on the first pass after the condition clears.
            if (schedule.WaitingSince is null)
            {
                schedule.WaitingSince = now;
                foreach (var work in due)
                {
                    await coordinator.RecordSkippedAsync(Start(repository, work, trigger), reason, cancellationToken).ConfigureAwait(false);
                }
            }

            return;
        }

        schedule.WaitingSince = null;
        foreach (var work in due)
        {
            switch (work)
            {
                case Work.Prune:
                    schedule.LastPruneAt = now;
                    break;
                case Work.DataVerify:
                    schedule.LastDataVerifyAt = now;
                    schedule.LastVerifyAt = now;
                    break;
                default:
                    schedule.LastVerifyAt = now;
                    break;
            }
        }

        var percent = schedule.DataVerifyPercent;
        _running[repository.Id] = 0;
        try
        {
            // The first run is recorded (and its start time taken) before the pass goes on; the rest follow it.
            var first = await coordinator.StartRunAsync(Start(repository, due[0], trigger), WorkOf(repository, due[0], percent), cancellationToken)
                .ConfigureAwait(false);
            _ = Task.Run(() => ContinueAsync(repository, first, due.Skip(1).ToList(), trigger, percent), CancellationToken.None);
        }
        catch
        {
            _running.TryRemove(repository.Id, out _);
            throw;
        }
    }

    /// <summary>Waits for each run to end before starting the next; the repository is free once the last ended.</summary>
    private async Task ContinueAsync(RepositoryRegistration repository, RunHandle first, List<Work> rest, string trigger, int percent)
    {
        try
        {
            await first.Ended.ConfigureAwait(false);
            foreach (var work in rest)
            {
                var run = await coordinator.StartRunAsync(Start(repository, work, trigger), WorkOf(repository, work, percent), CancellationToken.None)
                    .ConfigureAwait(false);
                await run.Ended.ConfigureAwait(false);
            }
        }
        catch (ServiceStoppingException)
        {
            // The rest comes due again after the restart.
        }
#pragma warning disable CA1031 // The scheduler keeps going: the maintenance comes due again on its next interval.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogMaintenanceFailed(logger, repository.Id, repository.Name, ex);
        }
        finally
        {
            _running.TryRemove(repository.Id, out _);
        }
    }

    /// <summary>The maintenance due at <paramref name="now"/>, in the order it runs.</summary>
    private static List<Work> Due(MaintenanceScheduleRecord schedule, DateTimeOffset now)
    {
        var due = new List<Work>();
        if (NextPrune(schedule) <= now)
        {
            due.Add(Work.Prune);
        }

        if (NextDataVerify(schedule) <= now)
        {
            due.Add(Work.DataVerify);
        }
        else if (NextVerify(schedule) <= now)
        {
            due.Add(Work.Verify);
        }

        return due;
    }

    private static RunStart Start(RepositoryRegistration repository, Work work, string trigger) =>
        new(work == Work.Prune ? RunKindValue.Prune : RunKindValue.Verify, repository, repository.OwnerSid, PlanScheduler.ScheduledLockWait, trigger)
        {
            Priority = RunPriority.Background,
        };

    /// <summary>
    /// The run's work. A verify's report names affected files only in the repository owner's snapshots, as it would for
    /// that account's own verify; the damage itself goes to the Event Log in full.
    /// </summary>
    private static RunWork WorkOf(RepositoryRegistration repository, Work work, int percent) => work switch
    {
        Work.Prune => MaintenanceRuns.Prune(new PruneRequest()),
        Work.DataVerify => MaintenanceRuns.Verify(new VerifyRequest { ReadData = true, ReadDataSubset = percent / 100.0 }, repository.OwnerSid),
        _ => MaintenanceRuns.Verify(new VerifyRequest(), repository.OwnerSid),
    };

    private static DateTimeOffset? After(DateTimeOffset last, int? days) => days is { } every ? last.AddDays(every) : null;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    [LoggerMessage(Level = LogLevel.Error, Message = "Maintenance of repository {RepositoryId} ({Repository}) could not run")]
    private static partial void LogMaintenanceFailed(ILogger logger, Guid repositoryId, string repository, Exception exception);
}
