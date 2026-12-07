using System.Collections.Concurrent;

using Google.Protobuf.WellKnownTypes;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Rpc;
using ShadowBackup.Service.State;

using ContractRetention = ShadowBackup.Contracts.RetentionPolicy;
using Duration = Google.Protobuf.WellKnownTypes.Duration;

namespace ShadowBackup.Service.Plans;

/// <summary>
/// What a scheduled run of each plan waits for, as the scheduler last found it. Kept in memory: the scheduler's first
/// pass after a start finds it again from the conditions themselves.
/// </summary>
internal sealed class PlanWaitingReasons
{
    private readonly ConcurrentDictionary<Guid, PlanWaitingReason> _reasons = new();

    /// <summary>What the plan's waiting run waits for; <see cref="PlanWaitingReason.None"/> when none waits or the reason is not known yet.</summary>
    public PlanWaitingReason Of(Guid planId) => _reasons.GetValueOrDefault(planId);

    /// <summary>Records what the plan waits for (<see cref="PlanWaitingReason.None"/>: nothing).</summary>
    public void Set(Guid planId, PlanWaitingReason reason)
    {
        if (reason == PlanWaitingReason.None)
        {
            _reasons.TryRemove(planId, out _);
        }
        else
        {
            _reasons[planId] = reason;
        }
    }
}

/// <summary>
/// Saved plans as clients see them (<see cref="PlanInfo"/>): the definition, the repository's name now, the schedule
/// (next run, waiting state and reason), and the plan's last backup and last success from run history.
/// </summary>
internal sealed class PlanInfos(StateDbContext db, PlanWaitingReasons waiting)
{
    /// <summary>The plan as clients see it.</summary>
    public async Task<PlanInfo> InfoAsync(PlanRecord plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var repository = await db.Repositories.AsNoTracking().SingleOrDefaultAsync(r => r.Id == plan.RepositoryId, cancellationToken).ConfigureAwait(false);
        var schedule = await db.PlanSchedules.FindAsync([plan.Id], cancellationToken).ConfigureAwait(false);
        return await InfoAsync(plan, repository, schedule, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The plan <paramref name="planId"/> as clients see it; <see langword="null"/> when it no longer exists.</summary>
    public async Task<PlanInfo?> InfoAsync(Guid planId, CancellationToken cancellationToken)
    {
        var plan = await db.Plans.Include(p => p.Triggers).AsNoTracking().SingleOrDefaultAsync(p => p.Id == planId, cancellationToken).ConfigureAwait(false);
        return plan is null ? null : await InfoAsync(plan, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Each of <paramref name="plans"/> as clients see it, by name (then owner).</summary>
    public async Task<List<PlanInfo>> InfosAsync(IEnumerable<PlanRecord> plans, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plans);
        var repositories = await db.Repositories.AsNoTracking().ToDictionaryAsync(r => r.Id, cancellationToken).ConfigureAwait(false);
        var schedules = await db.PlanSchedules.AsNoTracking().ToDictionaryAsync(s => s.PlanId, cancellationToken).ConfigureAwait(false);
        var infos = new List<PlanInfo>();
        foreach (var plan in plans.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.OwnerSid, StringComparer.Ordinal))
        {
            infos.Add(await InfoAsync(plan, repositories.GetValueOrDefault(plan.RepositoryId), schedules.GetValueOrDefault(plan.Id), cancellationToken).ConfigureAwait(false));
        }

        return infos;
    }

    private async Task<PlanInfo> InfoAsync(PlanRecord plan, RepositoryRegistration? repository, PlanScheduleRecord? schedule, CancellationToken cancellationToken)
    {
        var info = ToInfo(plan, repository, schedule);
        if (info.WaitingForConditions)
        {
            info.WaitingReason = waiting.Of(plan.Id);
        }

        // Runs a condition held back never ran: they are neither the last run nor a success.
        var backups = db.Runs.AsNoTracking().Where(r => r.PlanId == plan.Id && r.Kind == RunKindValue.Backup);
        var lastRun = await backups
            .Where(r => r.Status != RunStatusValue.Running && r.Status != RunStatusValue.Skipped)
            .OrderByDescending(r => r.StartedAt)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (lastRun is not null)
        {
            info.LastRun = RunsRpc.ToInfo(lastRun);
            var lastSuccess = lastRun.Status is RunStatusValue.Succeeded or RunStatusValue.CompletedWithWarnings
                ? lastRun
                : await backups
                    .Where(r => r.Status == RunStatusValue.Succeeded || r.Status == RunStatusValue.CompletedWithWarnings)
                    .OrderByDescending(r => r.StartedAt)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
            if (lastSuccess?.EndedAt is { } succeededAt)
            {
                info.LastSucceededAt = Timestamp.FromDateTimeOffset(succeededAt);
            }
        }

        return info;
    }

    /// <summary>The plan's definition and schedule, without its run history or waiting reason.</summary>
    internal static PlanInfo ToInfo(PlanRecord plan, RepositoryRegistration? repository, PlanScheduleRecord? schedule)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var definition = new PlanDefinition
        {
            Name = plan.Name,
            Repository = repository?.Name ?? plan.RepositoryId.ToString("D"),
            Conditions = new PlanConditions
            {
                NotOnBattery = plan.NotOnBattery,
                NotOnMeteredConnection = plan.NotOnMeteredConnection,
                WaitForIdle = plan.WaitForIdle,
                IdleMinutes = (uint)plan.IdleMinutes,
                IdleMaxWaitMinutes = (uint)plan.IdleMaxWaitMinutes,
            },
            Retention = new ContractRetention(),
            IncludeCloudOnlyFiles = plan.IncludeCloudOnlyFiles,
        };
        definition.Sources.AddRange(plan.Sources);
        definition.Excludes.AddRange(plan.Excludes);
        definition.Triggers.AddRange(plan.Triggers.OrderBy(t => t.Sequence).Select(ToTrigger));
        SetCount(plan.KeepLast, value => definition.Retention.KeepLast = value);
        SetCount(plan.KeepHourly, value => definition.Retention.KeepHourly = value);
        SetCount(plan.KeepDaily, value => definition.Retention.KeepDaily = value);
        SetCount(plan.KeepWeekly, value => definition.Retention.KeepWeekly = value);
        SetCount(plan.KeepMonthly, value => definition.Retention.KeepMonthly = value);
        SetCount(plan.KeepYearly, value => definition.Retention.KeepYearly = value);

        return new PlanInfo
        {
            Id = plan.Id.ToString("D"),
            OwnerSid = plan.OwnerSid,
            Definition = definition,
            RepositoryId = plan.RepositoryId.ToString("D"),
            RepositoryName = repository?.Name ?? string.Empty,
            Paused = plan.Paused,
            CreatedAt = Timestamp.FromDateTimeOffset(plan.CreatedAt),
            NextRunAt = !plan.Paused && schedule?.NextDueAt is { } next ? Timestamp.FromDateTimeOffset(next) : null,
            WaitingForConditions = !plan.Paused && schedule?.WaitingSince is not null,
        };
    }

    private static void SetCount(int? count, Action<uint> set)
    {
        if (count is { } value)
        {
            set((uint)value);
        }
    }

    private static PlanTrigger ToTrigger(PlanTriggerRecord trigger) => trigger.Kind switch
    {
        TriggerKindValue.Interval => new PlanTrigger
        {
            Interval = new IntervalTrigger { Every = Duration.FromTimeSpan(TimeSpan.FromMinutes(trigger.IntervalMinutes ?? 0)) },
        },
        TriggerKindValue.Daily => new PlanTrigger { Daily = new DailyTrigger { MinuteOfDay = (uint)(trigger.MinuteOfDay ?? 0) } },
        TriggerKindValue.Weekly => new PlanTrigger { Weekly = WeeklyOf(trigger) },
        _ => new PlanTrigger { DriveConnect = new DriveConnectTrigger() },
    };

    private static WeeklyTrigger WeeklyOf(PlanTriggerRecord trigger)
    {
        var weekly = new WeeklyTrigger { MinuteOfDay = (uint)(trigger.MinuteOfDay ?? 0) };
        var days = trigger.Days ?? WeekdaysValue.None;
        for (var day = 1; day <= 7; day++)
        {
            if (days.HasFlag((WeekdaysValue)(1 << (day - 1))))
            {
                weekly.Days.Add((Weekday)day);
            }
        }

        return weekly;
    }
}
