using Google.Protobuf.WellKnownTypes;

using Grpc.Core;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Plans;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.State;

using CoreBackupProgress = ShadowBackup.BackupProgress;
using Duration = Google.Protobuf.WellKnownTypes.Duration;

namespace ShadowBackup.Service.Rpc;

/// <summary><c>Runs</c>: start backups as runs of the service, watch and cancel them, and read run history.</summary>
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
            ?? throw new RpcException(new Status(StatusCode.NotFound, $"No repository named '{request.Repository}' is registered with the service."));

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
            caller.DemandOwnerOrAdministrator(active.OwnerSid, $"run {Short(id)}");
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

        caller.DemandOwnerOrAdministrator(active.OwnerSid, $"run {Short(id)}");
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

        var runs = await Visible(caller)
            .OrderByDescending(r => r.StartedAt)
            .Take(limit)
            .ToListAsync(context.CancellationToken)
            .ConfigureAwait(false);

        var reply = new ListRunsReply();
        reply.Runs.AddRange(runs.Select(ToInfo));
        return reply;
    }

    [AuthorizeCaller(CallerRequirement.OwnerOfResource)]
    public override async Task<GetRunReply> Get(GetRunRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var caller = Caller.Of(context);
        var id = await ResolveRunIdAsync(request.RunId, caller, context.CancellationToken).ConfigureAwait(false);
        var (run, warnings) = await LoadAsync(id, caller, context.CancellationToken).ConfigureAwait(false);

        var reply = new GetRunReply { Run = ToInfo(run) };
        reply.Warnings.AddRange(warnings.Select(ToWarning));
        return reply;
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
                        await stream.WriteAsync(new RunEvent { Progress = ToProgress(progress) }, cancellationToken).ConfigureAwait(false);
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
        foreach (var warning in finished.Warnings)
        {
            await stream.WriteAsync(new RunEvent { Warning = ToWarning(warning) }, cancellationToken).ConfigureAwait(false);
        }

        await stream.WriteAsync(new RunEvent { Ended = ToInfo(finished.Run) }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The runs the caller may see: their own, or every run for an administrator.</summary>
    private IQueryable<RunRecord> Visible(Caller caller)
    {
        var runs = db.Runs.AsNoTracking();
        var sid = caller.Sid.Value;
        return caller.IsAdministrator ? runs : runs.Where(r => r.OwnerSid == sid);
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

    /// <summary>A run from history with its warnings in order; refused unless the caller owns it or is an administrator.</summary>
    private async Task<(RunRecord Run, List<RunWarningRecord> Warnings)> LoadAsync(Guid id, Caller caller, CancellationToken cancellationToken)
    {
        var run = await db.Runs.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw NoSuchRun(id.ToString("D"));
        caller.DemandOwnerOrAdministrator(run.OwnerSid, $"run {Short(id)}");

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
            throw new RpcException(new Status(StatusCode.PermissionDenied, $"Permission denied: plan '{plan.Name}' belongs to another account; a backup can run only for one of your own plans."));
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
            Kind = run.Kind == RunKindValue.Backup ? RunKind.Backup : RunKind.Unspecified,
            Status = run.Status switch
            {
                RunStatusValue.Running => RunStatus.Running,
                RunStatusValue.Succeeded => RunStatus.Succeeded,
                RunStatusValue.CompletedWithWarnings => RunStatus.CompletedWithWarnings,
                RunStatusValue.Failed => RunStatus.Failed,
                RunStatusValue.Cancelled => RunStatus.Cancelled,
                RunStatusValue.Interrupted => RunStatus.Interrupted,
                _ => RunStatus.Unspecified,
            },
            OwnerSid = run.OwnerSid,
            RepositoryId = run.RepositoryId.ToString("D"),
            RepositoryName = run.RepositoryName,
            PlanName = run.PlanName ?? string.Empty,
            PlanId = run.PlanId?.ToString("D") ?? string.Empty,
            Trigger = run.Trigger,
            StartedAt = Timestamp.FromDateTimeOffset(run.StartedAt),
            EndedAt = run.EndedAt is { } ended ? Timestamp.FromDateTimeOffset(ended) : null,
            SnapshotId = run.SnapshotId ?? string.Empty,
            Error = run.Error ?? string.Empty,
            WarningCount = (uint)run.WarningCount,
        };
        info.Sources.AddRange(run.Sources);
        if (run.Files is { } files)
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

    private static Contracts.BackupProgress ToProgress(CoreBackupProgress progress) => new()
    {
        Files = progress.Files,
        Dirs = progress.Dirs,
        BytesRead = progress.BytesRead,
        BytesReused = progress.BytesReused,
        CurrentPath = progress.CurrentPath ?? string.Empty,
    };

    private static Contracts.RunWarning ToWarning(RunWarningRecord warning) =>
        new() { Path = warning.Path ?? string.Empty, Message = warning.Message };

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
