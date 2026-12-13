using System.Globalization;

using ShadowBackup.Contracts;

using CoreForgetResult = ShadowBackup.ForgetResult;
using CorePruneResult = ShadowBackup.PruneResult;
using CoreVerifyProblem = ShadowBackup.VerifyProblem;
using CoreVerifyResult = ShadowBackup.VerifyResult;
using Duration = Google.Protobuf.WellKnownTypes.Duration;

namespace ShadowBackup.Service.Runs;

/// <summary>
/// The work of verify, forget and prune runs and of the key changes (<see cref="RunWork"/>s for
/// <see cref="RunCoordinator.StartRunAsync"/>): each calls the engine and turns its result into what history records and
/// the report the clients watching the run get. A run outlives the call that started it, so these capture what they
/// need of the caller (SID, administrator or not) up front.
/// </summary>
internal static partial class MaintenanceRuns
{
    /// <summary>
    /// Verifies the repository. For a standard user (<paramref name="ownerSid"/> set) the report names affected files only
    /// in that user's own snapshots: other accounts' paths are not theirs to see. Damage found is a critical event, so it
    /// reaches the Windows Event Log whoever started the verify.
    /// </summary>
    public static RunWork Verify(VerifyRequest request, string? ownerSid) => async (repository, run, cancellationToken) =>
    {
        var result = await repository.VerifyAsync(request, run, cancellationToken).ConfigureAwait(false);
        if (result.Problems.Count > 0)
        {
            LogDamageFound(repository.Logger, run.Started.RepositoryName, run.Started.Id, result.Problems.Count, result.Problems[0].Subject, result.Problems[0].Message);
        }

        var problems = ownerSid is null ? result.Problems : await OwnAffectedOnlyAsync(repository, result.Problems, ownerSid, cancellationToken).ConfigureAwait(false);
        var found = result.Error is null && problems.Count > 0;
        var error = result.Error ?? (!found ? null : problems.Count == 1 ? "Verify found 1 problem." : $"Verify found {problems.Count} problems.");
        return new RunEnd(result.Outcome, result.Warnings)
        {
            Error = error,
            ErrorCode = found ? Contracts.ServiceMessageCodes.VerifyFoundProblems : null,
            ErrorArgs = found ? [problems.Count.ToString(CultureInfo.InvariantCulture)] : [],
            Report = new RunEvent { Verify = ToReport(result, problems) },
            Summarize = record =>
            {
                record.Packs = result.Summary.Packs;
                record.PacksDataRead = result.Summary.PacksDataRead;
                record.ProblemsFound = result.Problems.Count;
                record.DurationMs = (long)result.Summary.Duration.TotalMilliseconds;
            },
        };
    };

    /// <summary>Applies a retention policy; <see cref="ForgetRequest.Filter"/> already limits a standard user to their own snapshots.</summary>
    public static RunWork Forget(ForgetRequest request) => async (repository, run, cancellationToken) =>
    {
        var result = await repository.ForgetAsync(request, cancellationToken).ConfigureAwait(false);
        return new RunEnd(result.Outcome, result.Warnings)
        {
            Error = result.Error,
            Report = new RunEvent { Forget = ToReport(result) },
            Summarize = result.DryRun ? null : record =>
            {
                record.SnapshotsKept = result.Kept;
                record.SnapshotsRemoved = result.Removed;
            },
        };
    };

    public static RunWork Prune(PruneRequest request) => async (repository, run, cancellationToken) =>
    {
        var result = await repository.PruneAsync(request, run, cancellationToken).ConfigureAwait(false);
        return new RunEnd(result.Outcome, result.Warnings)
        {
            Error = result.Error,
            Report = new RunEvent { Prune = ToReport(result) },
            Summarize = result.DryRun ? null : record =>
            {
                record.PacksDeleted = result.Summary.PacksDeleted + result.Summary.UnreferencedPacksDeleted;
                record.PacksRepacked = result.Summary.PacksRepacked;
                record.BytesFreed = result.Summary.BytesFreed;
                record.DurationMs = (long)result.Summary.Duration.TotalMilliseconds;
            },
        };
    };

    /// <summary>Replaces the password. The master key stays the same, so the key the service stores keeps working.</summary>
    public static RunWork ChangePassword(Credential newPassword) => async (repository, run, cancellationToken) =>
    {
        await repository.ChangePasswordAsync(newPassword, cancellationToken).ConfigureAwait(false);
        return new RunEnd(RunOutcome.Succeeded, []);
    };

    /// <summary>Generates a new recovery key, handed to <paramref name="generated"/> (it is never recorded).</summary>
    public static RunWork NewRecoveryKey(Action<RecoveryKey> generated) => async (repository, run, cancellationToken) =>
    {
        generated(await repository.RotateRecoveryKeyAsync(cancellationToken).ConfigureAwait(false));
        return new RunEnd(RunOutcome.Succeeded, []);
    };

    /// <summary>The problems with only the affected entries in <paramref name="ownerSid"/>'s snapshots.</summary>
    private static async Task<IReadOnlyList<CoreVerifyProblem>> OwnAffectedOnlyAsync(
        Repository repository, IReadOnlyList<CoreVerifyProblem> problems, string ownerSid, CancellationToken cancellationToken)
    {
        if (problems.All(problem => problem.Affected.Count == 0))
        {
            return problems;
        }

        HashSet<string> own;
        try
        {
            own = (await repository.ListSnapshotsAsync(new SnapshotFilter { OwnerSid = ownerSid }, cancellationToken).ConfigureAwait(false))
                .Select(snapshot => snapshot.Id)
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (RepositoryException)
        {
            // A snapshot that cannot be read is one of the problems; without owners, show no affected entries at all.
            own = [];
        }

        return [.. problems.Select(problem => problem with { Affected = [.. problem.Affected.Where(affected => own.Contains(affected.SnapshotId))] })];
    }

    private static VerifyReport ToReport(CoreVerifyResult result, IReadOnlyList<CoreVerifyProblem> problems)
    {
        var summary = result.Summary;
        var report = new VerifyReport
        {
            Summary = new Contracts.VerifySummary
            {
                Snapshots = summary.Snapshots,
                IndexFiles = summary.IndexFiles,
                Packs = summary.Packs,
                PacksDataRead = summary.PacksDataRead,
                BlobsRead = summary.BlobsRead,
                UnreferencedPacks = summary.UnreferencedPacks,
                Duration = Duration.FromTimeSpan(summary.Duration),
            },
            Error = result.Error ?? string.Empty,
        };
        foreach (var problem in problems)
        {
            var reported = new Contracts.VerifyProblem { Subject = problem.Subject, Message = problem.Message };
            reported.Affected.AddRange(problem.Affected.Select(affected =>
                new Contracts.VerifyAffected { SnapshotId = affected.SnapshotId, Path = affected.Path ?? string.Empty }));
            report.Problems.Add(reported);
        }

        return report;
    }

    private static ForgetReport ToReport(CoreForgetResult result)
    {
        var report = new ForgetReport { DryRun = result.DryRun, Error = result.Error ?? string.Empty };
        foreach (var group in result.Groups)
        {
            var reported = new Contracts.RetentionGroup
            {
                PlanId = group.Plan?.Id.ToString("D") ?? string.Empty,
                PlanName = group.Plan?.Name ?? string.Empty,
            };
            if (group.Host is { } host)
            {
                reported.Host = host;
            }

            reported.Paths.AddRange(group.Paths);
            reported.Decisions.AddRange(group.Decisions.Select(decision => new Contracts.RetentionDecision
            {
                SnapshotId = decision.Snapshot.Id,
                Time = decision.Snapshot.Time.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                KeepReasons = (uint)decision.Reasons,
            }));
            report.Groups.Add(reported);
        }

        return report;
    }

    private static PruneReport ToReport(CorePruneResult result)
    {
        var summary = result.Summary;
        return new PruneReport
        {
            DryRun = result.DryRun,
            Error = result.Error ?? string.Empty,
            Summary = new Contracts.PruneSummary
            {
                Snapshots = summary.Snapshots,
                Packs = summary.Packs,
                PacksDeleted = summary.PacksDeleted,
                PacksRepacked = summary.PacksRepacked,
                PacksWritten = summary.PacksWritten,
                UnreferencedPacksDeleted = summary.UnreferencedPacksDeleted,
                IndexFilesDeleted = summary.IndexFilesDeleted,
                BlobsUnused = summary.BlobsUnused,
                BytesRepacked = summary.BytesRepacked,
                BytesFreed = summary.BytesFreed,
                Duration = Duration.FromTimeSpan(summary.Duration),
            },
        };
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Verify run {RunId} found {Problems} problem(s) in repository {Repository}: it is damaged. The first: {Subject}: {Problem}. Run 'shadow-backup runs show' for the run and 'shadow-backup verify --repo' for every problem and the snapshots they affect.")]
    private static partial void LogDamageFound(ILogger logger, string repository, Guid runId, int problems, string subject, string problem);
}
