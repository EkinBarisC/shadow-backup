using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Plans;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.Scheduling;
using ShadowBackup.Service.State;

using ContractRetention = ShadowBackup.Contracts.RetentionPolicy;
using Duration = Google.Protobuf.WellKnownTypes.Duration;

namespace ShadowBackup.Service.Rpc;

/// <summary><c>Plans</c>: save, list, edit, pause, resume and delete plans, and back one up now.</summary>
internal sealed partial class PlansRpc(
    StateDbContext db,
    SavedPlans plans,
    RegisteredRepositories registered,
    PlanRunner runner,
    PlanScheduler scheduler,
    TimeProvider time,
    ILogger<PlansRpc> logger) : Contracts.Plans.PlansBase
{
    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<CreatePlanReply> Create(CreatePlanRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var plan = new PlanRecord
        {
            Id = Guid.NewGuid(),
            OwnerSid = caller.Sid.Value,
            Name = string.Empty,
            CreatedAt = time.GetUtcNow(),
        };
        var repository = await ApplyAsync(plan, request.Definition ?? new PlanDefinition(), caller, context.CancellationToken).ConfigureAwait(false);

        db.Plans.Add(plan);
        var schedule = await scheduler.ResetAsync(db, plan, context.CancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);
        scheduler.Wake();
        LogCreated(logger, plan.Id, plan.Name, plan.OwnerSid);
        return new CreatePlanReply { Plan = ToInfo(plan, repository, schedule) };
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<ListPlansReply> List(ListPlansRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var visible = await plans.Visible(caller).ToListAsync(context.CancellationToken).ConfigureAwait(false);
        var repositories = await db.Repositories.AsNoTracking().ToDictionaryAsync(r => r.Id, context.CancellationToken).ConfigureAwait(false);
        var schedules = await db.PlanSchedules.AsNoTracking().ToDictionaryAsync(s => s.PlanId, context.CancellationToken).ConfigureAwait(false);

        var reply = new ListPlansReply();
        reply.Plans.AddRange(visible
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.OwnerSid, StringComparer.Ordinal)
            .Select(p => ToInfo(p, repositories.GetValueOrDefault(p.RepositoryId), schedules.GetValueOrDefault(p.Id))));
        return reply;
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<GetPlanReply> Get(GetPlanRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var plan = await plans.FindAsync(request.Plan, Caller.Of(context), context.CancellationToken).ConfigureAwait(false);
        return new GetPlanReply { Plan = await InfoAsync(plan, context.CancellationToken).ConfigureAwait(false) };
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<UpdatePlanReply> Update(UpdatePlanRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var plan = await plans.FindAsync(request.Plan, caller, context.CancellationToken).ConfigureAwait(false);
        var triggersBefore = TriggerText(plan.Triggers);
        var repository = await ApplyAsync(plan, request.Definition ?? new PlanDefinition(), caller, context.CancellationToken).ConfigureAwait(false);

        // New triggers count from now; other edits keep the schedule as it is.
        if (TriggerText(plan.Triggers) != triggersBefore)
        {
            await scheduler.ResetAsync(db, plan, context.CancellationToken).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);
        scheduler.Wake();
        LogUpdated(logger, plan.Id, plan.Name, caller.Sid.Value);
        return new UpdatePlanReply { Plan = await InfoAsync(plan, context.CancellationToken).ConfigureAwait(false) };
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<PausePlanReply> Pause(PausePlanRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return new PausePlanReply { Plan = await SetPausedAsync(request.Plan, paused: true, context).ConfigureAwait(false) };
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<ResumePlanReply> Resume(ResumePlanRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return new ResumePlanReply { Plan = await SetPausedAsync(request.Plan, paused: false, context).ConfigureAwait(false) };
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<DeletePlanReply> Delete(DeletePlanRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var plan = await plans.FindAsync(request.Plan, caller, context.CancellationToken).ConfigureAwait(false);
        var info = await InfoAsync(plan, context.CancellationToken).ConfigureAwait(false);

        // Only the definition goes: the plan's snapshots stay in the repository, and its runs in history.
        db.Plans.Remove(plan);
        await db.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);
        LogDeleted(logger, plan.Id, plan.Name, caller.Sid.Value);
        return new DeletePlanReply { Plan = info };
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task Run(RunPlanRequest request, IServerStreamWriter<RunEvent> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var plan = await plans.FindAsync(request.Plan, caller, context.CancellationToken).ConfigureAwait(false);

        // While the plan runs, this becomes its one follow-up run (shared with any other request meanwhile), and the
        // call waits for it to start. The run and its snapshot belong to the plan's owner, whoever asked for it.
        var requested = runner.Request(new PlanRun(plan.Id, RunTrigger.Manual, RunPriority.Normal, TimeSpan.FromSeconds(request.LockWaitSeconds)));
        RunHandle run;
        try
        {
            run = await requested.Run.WaitAsync(context.CancellationToken).ConfigureAwait(false);
        }
        catch (PlanNotRunnableException ex)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
        catch (ServiceStoppingException ex)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, ex.Message));
        }

        await RunsRpc.StreamAsync(run, responseStream, context.CancellationToken).ConfigureAwait(false);
    }

    private async Task<PlanInfo> SetPausedAsync(string nameOrId, bool paused, ServerCallContext context)
    {
        var caller = Caller.Of(context);
        var plan = await plans.FindAsync(nameOrId, caller, context.CancellationToken).ConfigureAwait(false);
        plan.Paused = paused;

        // A resumed plan counts from now: the time it was paused is not caught up.
        await scheduler.ResetAsync(db, plan, context.CancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(context.CancellationToken).ConfigureAwait(false);
        scheduler.Wake();
        LogPaused(logger, plan.Id, plan.Name, paused, caller.Sid.Value);
        return await InfoAsync(plan, context.CancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates <paramref name="definition"/> and writes it into <paramref name="plan"/>: a unique name for the owner, a
    /// registered repository, fully qualified sources the caller can read, valid triggers and retention.
    /// </summary>
    private async Task<RepositoryRegistration> ApplyAsync(PlanRecord plan, PlanDefinition definition, Caller caller, CancellationToken cancellationToken)
    {
        var name = definition.Name.Trim();
        if (name.Length == 0)
        {
            throw Invalid("Give the plan a name.", PlanFields.Name);
        }

        if (definition.Sources.Count == 0)
        {
            throw Invalid("Give at least one folder or file to back up.", PlanFields.Sources);
        }

        if (definition.Sources.FirstOrDefault(source => !Path.IsPathFullyQualified(source)) is { } relative)
        {
            throw Invalid($"Give each source as a fully qualified path; '{relative}' is not.", PlanFields.Sources, relative);
        }

        var sources = definition.Sources.Select(source => Path.GetFullPath(source.Trim())).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var triggers = definition.Triggers.Select((trigger, index) => ToRecord(trigger, index)).ToList();
        if (triggers.Count(t => t.Kind == TriggerKindValue.DriveConnect) > 1)
        {
            throw Invalid("A plan can have only one drive-connect trigger.", PlanFields.Triggers);
        }

        var retention = definition.Retention is { } given ? ToPolicy(given) : RetentionPolicy.Default;
        try
        {
            retention.Validate();
        }
        catch (ArgumentException ex)
        {
            throw Invalid(ex.Message, PlanFields.Retention);
        }

        var repository = await registered.FindAsync(definition.Repository, cancellationToken).ConfigureAwait(false)
            ?? throw FieldViolationTrailer.Refusal(
                StatusCode.NotFound,
                $"No repository named '{definition.Repository}' is registered with the service.",
                new FieldViolation { Field = PlanFields.Repository, Message = $"No repository named '{definition.Repository}' is registered with the service." });

        // The trigger watches the destination's volume; a registration from before volumes were recorded gets it now.
        if (triggers.Any(t => t.Kind == TriggerKindValue.DriveConnect) && !RegisteredRepositories.CaptureVolume(repository))
        {
            throw Invalid(repository.DestinationKind == State.DestinationKind.Smb
                ? $"A drive-connect trigger needs a repository on a local or external disk; '{repository.Name}' is on a network share."
                : $"A drive-connect trigger needs the disk of repository '{repository.Name}' connected when the plan is saved, to recognize it later.",
                PlanFields.Triggers);
        }

        var owner = plan.OwnerSid;
        var id = plan.Id;
        if (await db.Plans.AnyAsync(p => p.OwnerSid == owner && p.Name == name && p.Id != id, cancellationToken).ConfigureAwait(false))
        {
            throw FieldViolationTrailer.Refusal(
                StatusCode.AlreadyExists,
                $"A plan named '{name}' already exists. Choose another name.",
                new FieldViolation { Field = PlanFields.Name, Message = $"A plan named '{name}' already exists. Choose another name." });
        }

        SavedPlans.DemandReadableSources(sources, caller);

        plan.Name = name;
        plan.RepositoryId = repository.Id;
        plan.Sources = sources;
        plan.Excludes = [.. definition.Excludes.Where(exclude => exclude.Trim().Length > 0)];
        plan.Triggers.Clear();
        plan.Triggers.AddRange(triggers);
        plan.NotOnBattery = definition.Conditions?.NotOnBattery ?? false;
        plan.NotOnMeteredConnection = definition.Conditions?.NotOnMeteredConnection ?? false;
        plan.KeepLast = retention.KeepLast;
        plan.KeepHourly = retention.KeepHourly;
        plan.KeepDaily = retention.KeepDaily;
        plan.KeepWeekly = retention.KeepWeekly;
        plan.KeepMonthly = retention.KeepMonthly;
        plan.KeepYearly = retention.KeepYearly;
        plan.IncludeCloudOnlyFiles = definition.IncludeCloudOnlyFiles;
        return repository;
    }

    private async Task<PlanInfo> InfoAsync(PlanRecord plan, CancellationToken cancellationToken) => ToInfo(
        plan,
        await db.Repositories.AsNoTracking().SingleOrDefaultAsync(r => r.Id == plan.RepositoryId, cancellationToken).ConfigureAwait(false),
        await db.PlanSchedules.FindAsync([plan.Id], cancellationToken).ConfigureAwait(false));

    /// <summary>The triggers as comparable text, to tell whether an edit changed them.</summary>
    private static string TriggerText(IEnumerable<PlanTriggerRecord> triggers) =>
        string.Join(';', triggers.OrderBy(t => t.Sequence).Select(t => $"{t.Kind}/{t.IntervalMinutes}/{t.MinuteOfDay}/{(int?)t.Days}"));

    private static PlanTriggerRecord ToRecord(PlanTrigger trigger, int sequence)
    {
        var record = new PlanTriggerRecord { Sequence = sequence };
        switch (trigger.KindCase)
        {
            case PlanTrigger.KindOneofCase.Interval:
                var every = trigger.Interval.Every?.ToTimeSpan() ?? TimeSpan.Zero;
                if (every < TimeSpan.FromMinutes(1) || every.Ticks % TimeSpan.TicksPerMinute != 0 || every.TotalMinutes > int.MaxValue)
                {
                    throw Invalid("An interval trigger runs every whole number of minutes, at least one.", PlanFields.Triggers);
                }

                record.Kind = TriggerKindValue.Interval;
                record.IntervalMinutes = (int)every.TotalMinutes;
                break;
            case PlanTrigger.KindOneofCase.Daily:
                record.Kind = TriggerKindValue.Daily;
                record.MinuteOfDay = MinuteOfDay(trigger.Daily.MinuteOfDay);
                break;
            case PlanTrigger.KindOneofCase.Weekly:
                var days = trigger.Weekly.Days;
                if (days.Count == 0 || days.Any(day => day == Weekday.Unspecified || !System.Enum.IsDefined(day)) || days.Distinct().Count() != days.Count)
                {
                    throw Invalid("A weekly trigger needs one or more different days of the week.", PlanFields.Triggers);
                }

                record.Kind = TriggerKindValue.Weekly;
                record.MinuteOfDay = MinuteOfDay(trigger.Weekly.MinuteOfDay);
                record.Days = days.Aggregate(WeekdaysValue.None, (all, day) => all | (WeekdaysValue)(1 << ((int)day - 1)));
                break;
            case PlanTrigger.KindOneofCase.DriveConnect:
                record.Kind = TriggerKindValue.DriveConnect;
                break;
            default:
                throw Invalid("A trigger must be an interval, daily, weekly or drive-connect trigger.", PlanFields.Triggers);
        }

        return record;
    }

    private static int MinuteOfDay(uint minute) =>
        minute < 24 * 60 ? (int)minute : throw Invalid("A trigger's time of day must be between 00:00 and 23:59.", PlanFields.Triggers);

    private static RetentionPolicy ToPolicy(ContractRetention retention) => new()
    {
        KeepLast = Count(retention.HasKeepLast, retention.KeepLast),
        KeepHourly = Count(retention.HasKeepHourly, retention.KeepHourly),
        KeepDaily = Count(retention.HasKeepDaily, retention.KeepDaily),
        KeepWeekly = Count(retention.HasKeepWeekly, retention.KeepWeekly),
        KeepMonthly = Count(retention.HasKeepMonthly, retention.KeepMonthly),
        KeepYearly = Count(retention.HasKeepYearly, retention.KeepYearly),
    };

    private static int? Count(bool has, uint count) =>
        !has ? null : count <= int.MaxValue ? (int)count : throw Invalid("A retention count is too large.", PlanFields.Retention);

    internal static PlanInfo ToInfo(PlanRecord plan, RepositoryRegistration? repository, PlanScheduleRecord? schedule)
    {
        var definition = new PlanDefinition
        {
            Name = plan.Name,
            Repository = repository?.Name ?? plan.RepositoryId.ToString("D"),
            Conditions = new PlanConditions { NotOnBattery = plan.NotOnBattery, NotOnMeteredConnection = plan.NotOnMeteredConnection },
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

    /// <summary>InvalidArgument; with <paramref name="field"/>, the error is also that field's (or its <paramref name="value"/>'s).</summary>
    private static RpcException Invalid(string message, string? field = null, string value = "") => field is null
        ? new(new Status(StatusCode.InvalidArgument, message))
        : FieldViolationTrailer.Refusal(StatusCode.InvalidArgument, message, new FieldViolation { Field = field, Value = value, Message = message });

    [LoggerMessage(Level = LogLevel.Information, Message = "Plan {PlanId} ({PlanName}) created for {OwnerSid}")]
    private static partial void LogCreated(ILogger logger, Guid planId, string planName, string ownerSid);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plan {PlanId} ({PlanName}) edited by {CallerSid}")]
    private static partial void LogUpdated(ILogger logger, Guid planId, string planName, string callerSid);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plan {PlanId} ({PlanName}) paused={Paused} by {CallerSid}")]
    private static partial void LogPaused(ILogger logger, Guid planId, string planName, bool paused, string callerSid);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plan {PlanId} ({PlanName}) deleted by {CallerSid}; its snapshots are kept")]
    private static partial void LogDeleted(ILogger logger, Guid planId, string planName, string callerSid);
}
