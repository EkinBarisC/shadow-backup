using System.Globalization;
using System.Security.Principal;

using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Plans;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.State;

using CoreBackupProgress = ShadowBackup.BackupProgress;
using CorePruneProgress = ShadowBackup.PruneProgress;
using CoreRestoreProgress = ShadowBackup.RestoreProgress;
using CoreVerifyProgress = ShadowBackup.VerifyProgress;
using Duration = Google.Protobuf.WellKnownTypes.Duration;

namespace ShadowBackup.Service.Rpc;

/// <summary><c>Runs</c>: start backups and restores as runs of the service, watch and cancel them, and read run history.</summary>
internal sealed partial class RunsRpc(
    StateDbContext db,
    RegisteredRepositories registered,
    SavedPlans plans,
    RunCoordinator coordinator,
    ILogger<RunsRpc> logger) : Contracts.Runs.RunsBase
{
    private const int DefaultListLimit = 50;

    /// <summary>How often a watching client gets progress at most: often enough for a live line, not a flood.</summary>
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task Backup(StartBackupRequest request, IServerStreamWriter<RunEvent> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        if (request.Sources.Count == 0)
        {
            throw Invalid("Give at least one folder or file to back up.");
        }

        if (request.Sources.FirstOrDefault(source => !Path.IsPathFullyQualified(source)) is { } relative)
        {
            throw Invalid($"Give each source as a fully qualified path; '{relative}' is not.");
        }

        var registration = await registered.FindAsync(request.Repository, context.CancellationToken).ConfigureAwait(false)
            ?? throw Refusals.RepositoryNotRegistered(request.Repository);

        var backup = new BackupRequest([.. request.Sources])
        {
            Tags = [.. request.Tags],
            Excludes = [.. request.Excludes],
            ForceReread = request.ForceReread,
            IncludeCloudOnlyFiles = request.IncludeCloudOnlyFiles,
            Plan = await PlanOfAsync(request, registration, caller, context.CancellationToken).ConfigureAwait(false),
            OwnerSid = caller.Sid.Value,
        };

        // The run reads only what the caller may read, checked with a copy of the caller's token (ADR 0008).
        RunHandle run;
        try
        {
            run = await coordinator.StartBackupAsync(
                new BackupStart(registration, backup, OwnerAccess.OfCaller(caller), TimeSpan.FromSeconds(request.LockWaitSeconds)),
                context.CancellationToken).ConfigureAwait(false);
        }
        catch (ServiceStoppingException ex)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, ex.Message));
        }

        await StreamAsync(run, responseStream, context.CancellationToken).ConfigureAwait(false);
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task Verify(StartVerifyRequest request, IServerStreamWriter<RunEvent> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var subset = request.ReadDataSubset == 0 ? 1.0 : request.ReadDataSubset;
        if (subset is not (> 0 and <= 1))
        {
            throw Invalid("The share of packs to read must be above 0 and at most 1.");
        }

        var caller = Caller.Of(context);
        var verify = new VerifyRequest { ReadData = request.ReadData, ReadDataSubset = subset };
        var work = MaintenanceRuns.Verify(verify, caller.OwnerFilter);
        await StartAndStreamAsync(RunKindValue.Verify, request.Repository, request.LockWaitSeconds, work, responseStream, context).ConfigureAwait(false);
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task Forget(StartForgetRequest request, IServerStreamWriter<RunEvent> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var policy = request.Policy ?? throw Invalid("Give a retention policy.");
        var retention = new RetentionPolicy
        {
            KeepLast = policy.HasKeepLast ? (int)policy.KeepLast : null,
            KeepHourly = policy.HasKeepHourly ? (int)policy.KeepHourly : null,
            KeepDaily = policy.HasKeepDaily ? (int)policy.KeepDaily : null,
            KeepWeekly = policy.HasKeepWeekly ? (int)policy.KeepWeekly : null,
            KeepMonthly = policy.HasKeepMonthly ? (int)policy.KeepMonthly : null,
            KeepYearly = policy.HasKeepYearly ? (int)policy.KeepYearly : null,
        };
        try
        {
            retention.Validate();
        }
        catch (ArgumentException ex)
        {
            throw Invalid(ex.Message);
        }

        if (request.Paths.FirstOrDefault(path => !Path.IsPathFullyQualified(path)) is { } relative)
        {
            throw Invalid($"Give each path as a fully qualified path; '{relative}' is not.");
        }

        // A standard user forgets among their own snapshots only; unowned ones (made offline or before M2) are the administrators'.
        var caller = Caller.Of(context);
        var forget = new ForgetRequest(retention)
        {
            Filter = new SnapshotFilter
            {
                Paths = [.. request.Paths],
                Tags = [.. request.Tags],
                Plan = request.Plan.Length > 0 ? request.Plan : null,
                OwnerSid = caller.OwnerFilter,
            },
            DryRun = request.DryRun,
        };
        await StartAndStreamAsync(RunKindValue.Forget, request.Repository, request.LockWaitSeconds, MaintenanceRuns.Forget(forget), responseStream, context)
            .ConfigureAwait(false);
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task Prune(StartPruneRequest request, IServerStreamWriter<RunEvent> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        if (request.WasteThreshold is not (>= 0 and <= 1))
        {
            throw Invalid("The waste threshold must be from 0 to 1.");
        }

        var prune = new PruneRequest { WasteThreshold = request.WasteThreshold, DryRun = request.DryRun };
        await StartAndStreamAsync(RunKindValue.Prune, request.Repository, request.LockWaitSeconds, MaintenanceRuns.Prune(prune), responseStream, context)
            .ConfigureAwait(false);
    }

    /// <summary>Starts a run of <paramref name="work"/> on a registered repository for the caller and streams it, as <see cref="Backup"/> does.</summary>
    private async Task StartAndStreamAsync(
        RunKindValue kind, string repository, uint lockWaitSeconds, RunWork work, IServerStreamWriter<RunEvent> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        var caller = Caller.Of(context);
        var registration = await registered.FindAsync(repository, context.CancellationToken).ConfigureAwait(false)
            ?? throw Refusals.RepositoryNotRegistered(repository);

        RunHandle run;
        try
        {
            run = await coordinator.StartRunAsync(
                new RunStart(kind, registration, caller.Sid.Value, TimeSpan.FromSeconds(lockWaitSeconds)), work, context.CancellationToken).ConfigureAwait(false);
        }
        catch (ServiceStoppingException ex)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, ex.Message));
        }

        await StreamAsync(run, responseStream, context.CancellationToken).ConfigureAwait(false);
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task Restore(StartRestoreRequest request, IServerStreamWriter<RunEvent> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        if (!Path.IsPathFullyQualified(request.Target))
        {
            throw Invalid($"Give the restore target as a fully qualified path; '{request.Target}' is not.");
        }

        // A standard user must not plant files with crafted owners and ACLs through the LocalSystem service.
        if (request.RestoreSecurityDescriptors && !caller.IsAdministrator)
        {
            throw new RpcException(new Status(
                StatusCode.PermissionDenied,
                "Permission denied: Restoring the stored permissions (owner, group and ACL) requires an administrator. "
                + "Restore without them, or run the command from an elevated prompt with an account in Administrators."));
        }

        var registration = await SnapshotAccess.FindAsync(registered, request.Repository, context.CancellationToken).ConfigureAwait(false);
        SnapshotInfo snapshot;
        using (var opened = await SnapshotAccess.OpenAsync(registered, registration, context.CancellationToken).ConfigureAwait(false))
        {
            snapshot = await SnapshotAccess.ResolveAsync(opened.Repository, request.Snapshot, caller, context.CancellationToken).ConfigureAwait(false);
        }

        var restore = new RestoreRequest(snapshot.Id, request.Target)
        {
            Paths = [.. request.Paths],
            Conflicts = request.Conflicts switch
            {
                RestoreConflictPolicy.Skip => ConflictPolicy.Skip,
                RestoreConflictPolicy.Overwrite => ConflictPolicy.Overwrite,
                RestoreConflictPolicy.KeepBoth => ConflictPolicy.KeepBoth,
                _ => null,
            },
            RestoreSecurityDescriptors = request.RestoreSecurityDescriptors,
        };

        // The run's own copy of the caller's token: the call's copy is disposed when the call ends, the run may go on.
        var token = new WindowsIdentity(caller.Identity.Token);
        RunHandle run;
        try
        {
            run = await coordinator.StartRestoreAsync(
                new RestoreStart(registration, restore, caller.Sid.Value, token, TimeSpan.FromSeconds(request.LockWaitSeconds)),
                context.CancellationToken).ConfigureAwait(false);
        }
        catch (ServiceStoppingException ex)
        {
            token.Dispose();
            throw new RpcException(new Status(StatusCode.Unavailable, ex.Message));
        }
        catch
        {
            token.Dispose();
            throw;
        }

        await StreamAsync(run, responseStream, context.CancellationToken).ConfigureAwait(false);
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task Attach(AttachRunRequest request, IServerStreamWriter<RunEvent> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var id = await ResolveRunIdAsync(request.RunId, caller, context.CancellationToken).ConfigureAwait(false);

        if (coordinator.FindActive(id) is { } active)
        {
            caller.DemandOwnerOrAdministrator(active.OwnerSid, OwnedResource.Run, Short(id));
            await StreamAsync(active, responseStream, context.CancellationToken).ConfigureAwait(false);
            return;
        }

        // It ended before or while this call looked for it: replay how it ended.
        var (run, warnings) = await LoadAsync(id, caller, context.CancellationToken).ConfigureAwait(false);
        await responseStream.WriteAsync(new RunEvent { Started = ToInfo(run) }, context.CancellationToken).ConfigureAwait(false);
        await WriteEndAsync(responseStream, new FinishedRun(run, warnings), context.CancellationToken).ConfigureAwait(false);
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<CancelRunReply> Cancel(CancelRunRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var id = await ResolveRunIdAsync(request.RunId, caller, context.CancellationToken).ConfigureAwait(false);

        if (coordinator.FindActive(id) is not { } active)
        {
            var (run, _) = await LoadAsync(id, caller, context.CancellationToken).ConfigureAwait(false);
            throw new RpcException(new Status(
                StatusCode.FailedPrecondition, $"Run {Short(id)} is not in progress; it ended {StatusText(run.Status)}."));
        }

        caller.DemandOwnerOrAdministrator(active.OwnerSid, OwnedResource.Run, Short(id));
        active.Cancel();
        LogCancelRequested(logger, id, caller.Sid.Value);
        return new CancelRunReply { Run = ToInfo(active.Started) };
    }

    [AuthorizeCaller(CallerRequirement.AnyMember)]
    public override async Task<ListRunsReply> List(ListRunsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var limit = request.Limit == 0 ? DefaultListLimit : (int)Math.Min(request.Limit, int.MaxValue);

        var runs = Filtered(Visible(caller), request);
        if (request.PageToken.Length > 0)
        {
            // Newest first, ties broken by ID: the next page starts strictly after the last run of the previous one,
            // so runs that start meanwhile (always newer) never shift it.
            var (after, afterId) = ParsePageToken(request.PageToken);
            runs = runs.Where(r => r.StartedAt < after || (r.StartedAt == after && r.Id.CompareTo(afterId) < 0));
        }

        var page = await runs
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.Id)
            .Take(limit + 1)
            .ToListAsync(context.CancellationToken)
            .ConfigureAwait(false);

        var reply = new ListRunsReply();
        reply.Runs.AddRange(page.Take(limit).Select(ToInfo));
        if (page.Count > limit)
        {
            var last = page[limit - 1];
            reply.NextPageToken = string.Create(CultureInfo.InvariantCulture, $"{last.StartedAt.UtcTicks}_{last.Id:N}");
        }

        return reply;
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<GetRunReply> Get(GetRunRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var id = await ResolveRunIdAsync(request.RunId, caller, context.CancellationToken).ConfigureAwait(false);
        var run = await LoadRunAsync(id, caller, context.CancellationToken).ConfigureAwait(false);

        var warnings = db.RunWarnings.AsNoTracking().Where(w => w.RunId == id);
        if (request.WarningPageToken.Length > 0)
        {
            var after = int.TryParse(request.WarningPageToken, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
                ? sequence
                : throw Invalid("The warning page token is not one this service gave; read the warnings again from the first page.");
            warnings = warnings.Where(w => w.Sequence > after);
        }

        // The text filter runs here rather than in SQLite, whose LIKE folds only ASCII case. Warnings stream in order,
        // so a page reads only as far as it needs.
        var filter = request.WarningFilter.Trim();
        var limit = request.WarningLimit == 0 ? int.MaxValue : (int)Math.Min(request.WarningLimit, int.MaxValue - 1);
        var page = new List<RunWarningRecord>();
        var more = false;
        await foreach (var warning in warnings.OrderBy(w => w.Sequence).AsAsyncEnumerable().WithCancellation(context.CancellationToken).ConfigureAwait(false))
        {
            if (filter.Length > 0 && !Contains(warning.Path, filter) && !Contains(warning.Message, filter))
            {
                continue;
            }

            if (page.Count == limit)
            {
                more = true;
                break;
            }

            page.Add(warning);
        }

        var reply = new GetRunReply { Run = ToInfo(run) };
        reply.Warnings.AddRange(page.Select(ToWarning));
        if (more)
        {
            reply.NextWarningPageToken = page[^1].Sequence.ToString(CultureInfo.InvariantCulture);
        }

        return reply;

        static bool Contains(string? text, string value) =>
            text is not null && CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, value, CompareOptions.IgnoreCase) >= 0;
    }

    /// <summary>
    /// Streams a run in progress: how it started, its progress (at most every <see cref="ProgressInterval"/>), then
    /// every warning and how it ended. A client that goes away stops the stream, never the run.
    /// </summary>
    internal static async Task StreamAsync(RunHandle run, IServerStreamWriter<RunEvent> stream, CancellationToken cancellationToken)
    {
        try
        {
            await stream.WriteAsync(new RunEvent { Started = ToInfo(run.Started) }, cancellationToken).ConfigureAwait(false);
            using (var subscription = run.Watch())
            {
                while (await subscription.Progress.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (subscription.Progress.TryRead(out var progress))
                    {
                        await stream.WriteAsync(ToEvent(progress), cancellationToken).ConfigureAwait(false);
                        await Task.Delay(ProgressInterval, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            var finished = await run.Ended.WaitAsync(cancellationToken).ConfigureAwait(false);
            await WriteEndAsync(stream, finished, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client disconnected; the run goes on.
        }
    }

    private static async Task WriteEndAsync(IServerStreamWriter<RunEvent> stream, FinishedRun finished, CancellationToken cancellationToken)
    {
        if (finished.Report is { } report)
        {
            await stream.WriteAsync(report, cancellationToken).ConfigureAwait(false);
        }

        foreach (var warning in finished.Warnings)
        {
            await stream.WriteAsync(new RunEvent { Warning = ToWarning(warning) }, cancellationToken).ConfigureAwait(false);
        }

        await stream.WriteAsync(new RunEvent { Ended = ToInfo(finished.Run) }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The runs the caller may see: their own, or every run for an administrator.</summary>
    private IQueryable<RunRecord> Visible(Caller caller)
    {
        return db.Runs.AsNoTracking().VisibleTo(caller);
    }

    /// <summary>The start time and ID of the last run of the previous page, as <see cref="List"/> wrote them.</summary>
    private static (DateTimeOffset StartedAt, Guid Id) ParsePageToken(string token)
    {
        var parts = token.Split('_');
        return parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks <= DateTimeOffset.MaxValue.UtcTicks
            && Guid.TryParseExact(parts[1], "N", out var id)
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), id)
            : throw Invalid("The page token is not one this service gave; list again from the first page.");
    }

    /// <summary>The runs a list request's filters keep.</summary>
    private static IQueryable<RunRecord> Filtered(IQueryable<RunRecord> runs, ListRunsRequest request)
    {
        var plan = request.Plan.Trim();
        if (plan.Length > 0)
        {
            runs = Guid.TryParse(plan, out var planId)
                ? runs.Where(r => r.PlanId == planId)
                : runs.Where(r => r.PlanName == plan);
        }

        var repository = request.Repository.Trim();
        if (repository.Length > 0)
        {
            runs = Guid.TryParse(repository, out var repositoryId)
                ? runs.Where(r => r.RepositoryId == repositoryId)
                : runs.Where(r => r.RepositoryName == repository);
        }

        // The contract's kinds and statuses carry the stored numbers (both are "never renumber").
        if (request.Kinds.Count > 0)
        {
            var kinds = request.Kinds.Select(kind => (RunKindValue)(int)kind).ToList();
            runs = runs.Where(r => kinds.Contains(r.Kind));
        }

        if (request.Outcomes.Count > 0)
        {
            var statuses = request.Outcomes.Select(status => (RunStatusValue)(int)status).ToList();
            runs = runs.Where(r => statuses.Contains(r.Status));
        }

        // Start times are stored in UTC; compare in UTC so the stored numbers order as the times do.
        if (request.From is { } from)
        {
            var since = from.ToDateTimeOffset().ToUniversalTime();
            runs = runs.Where(r => r.StartedAt >= since);
        }

        if (request.To is { } to)
        {
            var before = to.ToDateTimeOffset().ToUniversalTime();
            runs = runs.Where(r => r.StartedAt < before);
        }

        return runs;
    }

    /// <summary>The run a full ID or a unique prefix of one names, among the runs the caller may see.</summary>
    private async Task<Guid> ResolveRunIdAsync(string idOrPrefix, Caller caller, CancellationToken cancellationToken)
    {
        var text = idOrPrefix.Trim();
        if (Guid.TryParse(text, out var id))
        {
            return id;
        }

        if (text.Length == 0)
        {
            throw Invalid("Give a run ID (or the start of one).");
        }

        var ids = await Visible(caller).Select(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var matches = ids.Where(candidate => candidate.ToString("D").StartsWith(text, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw NoSuchRun(text),
            _ => throw Invalid($"'{text}' matches more than one run; give more of its ID."),
        };
    }

    /// <summary>A run from history; refused unless the caller owns it or is an administrator.</summary>
    private async Task<RunRecord> LoadRunAsync(Guid id, Caller caller, CancellationToken cancellationToken)
    {
        var run = await db.Runs.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw NoSuchRun(id.ToString("D"));
        caller.DemandOwnerOrAdministrator(run.OwnerSid, OwnedResource.Run, Short(id));
        return run;
    }

    /// <summary>A run from history with its warnings in order; refused unless the caller owns it or is an administrator.</summary>
    private async Task<(RunRecord Run, List<RunWarningRecord> Warnings)> LoadAsync(Guid id, Caller caller, CancellationToken cancellationToken)
    {
        var run = await LoadRunAsync(id, caller, cancellationToken).ConfigureAwait(false);
        var warnings = await db.RunWarnings.AsNoTracking()
            .Where(w => w.RunId == id)
            .OrderBy(w => w.Sequence)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return (run, warnings);
    }

    /// <summary>
    /// The saved plan the backup is recorded under: one of the caller's own plans, into the same repository; none when
    /// the request names no plan.
    /// </summary>
    private async Task<SnapshotPlan?> PlanOfAsync(StartBackupRequest request, RepositoryRegistration repository, Caller caller, CancellationToken cancellationToken)
    {
        if (request.Plan.Trim().Length == 0)
        {
            return null;
        }

        var plan = await plans.FindAsync(request.Plan, caller, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(plan.OwnerSid, caller.Sid.Value, StringComparison.OrdinalIgnoreCase))
        {
            throw ErrorDetailTrailer.Refusal(
                StatusCode.PermissionDenied,
                ServiceMessageCodes.PlanOfAnotherAccount,
                $"Permission denied: plan '{plan.Name}' belongs to another account; a backup can run only for one of your own plans.",
                plan.Name);
        }

        return plan.RepositoryId == repository.Id
            ? new SnapshotPlan(plan.Id, plan.Name)
            : throw Invalid($"Plan '{plan.Name}' backs up into another repository; a backup for it must go into that one.");
    }

    internal static RunInfo ToInfo(RunRecord run)
    {
        var info = new RunInfo
        {
            Id = run.Id.ToString("D"),
            Kind = run.Kind switch
            {
                RunKindValue.Backup => RunKind.Backup,
                RunKindValue.Restore => RunKind.Restore,
                RunKindValue.Verify => RunKind.Verify,
                RunKindValue.Forget => RunKind.Forget,
                RunKindValue.Prune => RunKind.Prune,
                RunKindValue.ChangePassword => RunKind.ChangePassword,
                RunKindValue.NewRecoveryKey => RunKind.NewRecoveryKey,
                _ => RunKind.Unspecified,
            },
            Status = run.Status switch
            {
                RunStatusValue.Running => RunStatus.Running,
                RunStatusValue.Succeeded => RunStatus.Succeeded,
                RunStatusValue.CompletedWithWarnings => RunStatus.CompletedWithWarnings,
                RunStatusValue.Failed => RunStatus.Failed,
                RunStatusValue.Cancelled => RunStatus.Cancelled,
                RunStatusValue.Interrupted => RunStatus.Interrupted,
                RunStatusValue.Skipped => RunStatus.Skipped,
                _ => RunStatus.Unspecified,
            },
            OwnerSid = run.OwnerSid,
            RepositoryId = run.RepositoryId.ToString("D"),
            RepositoryName = run.RepositoryName,
            PlanName = run.PlanName ?? string.Empty,
            PlanId = run.PlanId?.ToString("D") ?? string.Empty,
            Trigger = run.Trigger,
            TriggerDetails = run.TriggerDetails ?? string.Empty,
            TriggerDetailsCode = run.TriggerDetailsCode ?? string.Empty,
            StartedAt = Timestamp.FromDateTimeOffset(run.StartedAt),
            EndedAt = run.EndedAt is { } ended ? Timestamp.FromDateTimeOffset(ended) : null,
            SnapshotId = run.SnapshotId ?? string.Empty,
            Error = run.Error ?? string.Empty,
            ErrorCode = run.ErrorCode ?? string.Empty,
            WarningCount = (uint)run.WarningCount,
            Target = run.TargetPath ?? string.Empty,
        };
        info.Sources.AddRange(run.Sources);
        info.ErrorArgs.AddRange(run.ErrorArgs ?? []);
        info.TriggerDetailsArgs.AddRange(run.TriggerDetailsArgs ?? []);
        if (run.Kind == RunKindValue.Restore)
        {
            if (run.Files is { } restored)
            {
                info.RestoreSummary = new Contracts.RestoreSummary
                {
                    Files = restored,
                    Dirs = run.Dirs ?? 0,
                    BytesWritten = run.BytesWritten ?? 0,
                    FilesSkipped = run.FilesSkipped ?? 0,
                    FilesFailed = run.FilesFailed ?? 0,
                    FilesKeptBoth = run.FilesKeptBoth ?? 0,
                    Duration = Duration.FromTimeSpan(TimeSpan.FromMilliseconds(run.DurationMs ?? 0)),
                };
            }
        }
        else if (run.Kind == RunKindValue.Verify)
        {
            if (run.ProblemsFound is { } problems)
            {
                info.VerifySummary = new VerifyRunSummary
                {
                    Packs = run.Packs ?? 0,
                    PacksDataRead = run.PacksDataRead ?? 0,
                    Problems = problems,
                    Duration = Duration.FromTimeSpan(TimeSpan.FromMilliseconds(run.DurationMs ?? 0)),
                };
            }
        }
        else if (run.Kind == RunKindValue.Prune)
        {
            if (run.BytesFreed is { } freed)
            {
                info.PruneSummary = new PruneRunSummary
                {
                    PacksDeleted = run.PacksDeleted ?? 0,
                    PacksRepacked = run.PacksRepacked ?? 0,
                    BytesFreed = freed,
                    Duration = Duration.FromTimeSpan(TimeSpan.FromMilliseconds(run.DurationMs ?? 0)),
                };
            }
        }
        else if (run.Kind == RunKindValue.Forget)
        {
            if (run.SnapshotsRemoved is { } removed)
            {
                info.ForgetSummary = new ForgetRunSummary { Kept = run.SnapshotsKept ?? 0, Removed = removed };
            }
        }
        else if (run.Files is { } files)
        {
            info.Summary = new Contracts.BackupSummary
            {
                Files = files,
                Dirs = run.Dirs ?? 0,
                BytesRead = run.BytesRead ?? 0,
                BytesAdded = run.BytesAdded ?? 0,
                Warnings = (uint)run.WarningCount,
                Duration = Duration.FromTimeSpan(TimeSpan.FromMilliseconds(run.DurationMs ?? 0)),
            };
        }

        return info;
    }

    /// <summary>A run's progress, as the feed event of its kind.</summary>
    private static RunEvent ToEvent(object progress) => progress switch
    {
        CoreBackupProgress backup => new RunEvent { Progress = ToProgress(backup) },
        CoreRestoreProgress restore => new RunEvent { RestoreProgress = ToProgress(restore) },
        CorePruneProgress prune => new RunEvent { PruneProgress = ToProgress(prune) },
        CoreVerifyProgress verify => new RunEvent { VerifyProgress = ToProgress(verify) },
        _ => throw new ArgumentException($"A run reported progress of an unknown kind: {progress.GetType().Name}.", nameof(progress)),
    };

    /// <summary>A backup's progress, as the contract carries it on the run stream and in the event feed.</summary>
    internal static Contracts.BackupProgress ToProgress(CoreBackupProgress backup) => new()
    {
        Files = backup.Files,
        Dirs = backup.Dirs,
        BytesRead = backup.BytesRead,
        BytesReused = backup.BytesReused,
        BytesAdded = backup.BytesAdded,
        TotalFiles = backup.TotalFiles,
        TotalBytes = backup.TotalBytes,
        CountingFinished = backup.CountingFinished,
        CountingFailed = backup.CountingFailed,
        CurrentPath = backup.CurrentPath ?? string.Empty,
    };

    /// <summary>A restore's progress, as the contract carries it on the run stream and in the event feed.</summary>
    internal static Contracts.RestoreProgress ToProgress(CoreRestoreProgress restore) => new()
    {
        FilesTotal = restore.FilesTotal,
        BytesTotal = restore.BytesTotal,
        FilesDone = restore.FilesDone,
        BytesDone = restore.BytesDone,
        CurrentPath = restore.CurrentPath ?? string.Empty,
    };

    /// <summary>A prune's progress, as the contract carries it on the run stream and in the event feed.</summary>
    internal static Contracts.PruneProgress ToProgress(CorePruneProgress prune) => new()
    {
        Step = prune.Phase switch
        {
            PrunePhase.Mark => PruneStep.Mark,
            PrunePhase.Plan => PruneStep.Plan,
            PrunePhase.Repack => PruneStep.Repack,
            PrunePhase.Reindex => PruneStep.Reindex,
            PrunePhase.Delete => PruneStep.Delete,
            _ => throw new ArgumentOutOfRangeException(nameof(prune), prune.Phase, "Unknown prune step."),
        },
    };

    /// <summary>A verify's progress, as the contract carries it on the run stream and in the event feed.</summary>
    internal static Contracts.VerifyProgress ToProgress(CoreVerifyProgress verify) => new()
    {
        PacksTotal = verify.Packs,
        PacksDone = verify.PacksChecked,
        BytesTotal = verify.BytesTotal,
        BytesDone = verify.BytesDone,
        Problems = verify.Problems,
        ReadData = verify.ReadsData,
        ReadsSample = verify.ReadsSample,
    };

    private static Contracts.RunWarning ToWarning(RunWarningRecord warning)
    {
        var reply = new Contracts.RunWarning { Path = warning.Path ?? string.Empty, Message = warning.Message, Code = warning.Code ?? string.Empty };
        reply.Args.AddRange(warning.Args ?? []);
        return reply;
    }

    private static string StatusText(RunStatusValue status) => status switch
    {
        RunStatusValue.CompletedWithWarnings => "completed with warnings",
        _ => status.ToString().ToLowerInvariant(),
    };

    private static string Short(Guid id) => id.ToString("D")[..8];

    private static RpcException NoSuchRun(string id) => new(new Status(StatusCode.NotFound, $"No run '{id}' is in your run history."));

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));

    [LoggerMessage(Level = LogLevel.Information, Message = "Cancellation of run {RunId} requested by {CallerSid}")]
    private static partial void LogCancelRequested(ILogger logger, Guid runId, string callerSid);
}
