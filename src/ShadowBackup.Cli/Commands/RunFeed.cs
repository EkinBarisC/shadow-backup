using Grpc.Core;

using ShadowBackup.Contracts;

using ContractWarning = ShadowBackup.Contracts.RunWarning;
using CoreProgress = ShadowBackup.BackupProgress;
using CoreRestoreProgress = ShadowBackup.RestoreProgress;
using RestoreSummary = ShadowBackup.RestoreSummary;

namespace ShadowBackup.Cli.Commands;

/// <summary>
/// Follows a run's event feed from the service (<c>backup</c>, <c>restore</c>, <c>verify</c>, <c>forget</c>,
/// <c>prune</c>, <c>runs attach</c>): draws its live progress and collects its warnings and report until it ends, then
/// writes the result the way the in-process command does, with the same exit codes.
/// </summary>
internal static class RunFeed
{
    /// <summary>
    /// Starts a run with <paramref name="start"/> and follows it to the end; Ctrl+C cancels the run in the service.
    /// The call is not tied to Ctrl+C: the feed is read until the service says how the (cancelled) run ended.
    /// </summary>
    public static async Task<FollowedRun> StartAsync(
        CommandContext context,
        Func<Contracts.Runs.RunsClient, AsyncServerStreamingCall<RunEvent>> start,
        CancellationToken cancellationToken)
    {
        using var channel = context.CreateServiceChannel();
        var client = new Contracts.Runs.RunsClient(channel);
        using var call = start(client);
        return await FollowAsync(context, client, call.ResponseStream, cancelRunOnInterrupt: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes how any run ended, the way the in-process command of its kind does (<c>runs attach</c>, <c>restore</c>).</summary>
    /// <param name="context">The command.</param>
    /// <param name="run">The run as it ended.</param>
    /// <param name="restoreTarget">A restore's target as the user typed it; <see langword="null"/> for the run's own (full) path.</param>
    public static Task<ExitCode> WriteResultAsync(CommandContext context, FollowedRun run, string? restoreTarget = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.Run.Kind switch
        {
            RunKind.Backup => WriteBackupResultAsync(context, run),
            RunKind.Restore => WriteRestoreResultAsync(context, run, restoreTarget ?? run.Run.Target),
            RunKind.Verify => VerifyCommand.WriteServiceResultAsync(context, run),
            RunKind.Forget => ForgetCommand.WriteServiceResultAsync(context, run, json: false),
            RunKind.Prune => PruneCommand.WriteServiceResultAsync(context, run),
            _ => WriteEndAsync(context, run),
        };
    }

    /// <summary>
    /// Writes the warnings and the error of a run that ended without a report (it never got to the operation itself:
    /// an unreachable repository, a forgotten key; or it was interrupted) and returns its exit code; or returns
    /// <see langword="null"/> and writes nothing when there is a report to write.
    /// </summary>
    public static async Task<ExitCode?> WriteWithoutReportAsync(CommandContext context, FollowedRun run, bool hasReport)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (hasReport && run.Run.Status != RunStatus.Interrupted)
        {
            return null;
        }

        return await WriteEndAsync(context, run).ConfigureAwait(false);
    }

    /// <summary>The engine's outcome for how a run ended.</summary>
    public static RunOutcome OutcomeOf(RunStatus status) => status switch
    {
        RunStatus.Succeeded => RunOutcome.Succeeded,
        RunStatus.CompletedWithWarnings => RunOutcome.CompletedWithWarnings,
        RunStatus.Cancelled => RunOutcome.Cancelled,
        _ => RunOutcome.Failed,
    };

    /// <summary>A run's warnings and its error only, with the exit code of how it ended.</summary>
    private static async Task<ExitCode> WriteEndAsync(CommandContext context, FollowedRun run)
    {
        var info = run.Run;
        await context.WriteWarningsAsync(run.Warnings).ConfigureAwait(false);
        if (info.Status == RunStatus.Interrupted)
        {
            await context.Host.Error.WriteLineAsync($"error: The run was interrupted: {info.Error}").ConfigureAwait(false);
            return ExitCode.Failure;
        }

        return await context.ExitCodeForAsync(OutcomeOf(info.Status), info.Error).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads <paramref name="events"/> until the run ends. With <paramref name="cancelRunOnInterrupt"/>, Ctrl+C
    /// (<paramref name="cancellationToken"/>) cancels the run in the service and keeps following it until it ends
    /// Cancelled; otherwise Ctrl+C only stops watching (the run goes on).
    /// </summary>
    public static async Task<FollowedRun> FollowAsync(
        CommandContext context,
        Contracts.Runs.RunsClient client,
        IAsyncStreamReader<RunEvent> events,
        bool cancelRunOnInterrupt,
        CancellationToken cancellationToken)
    {
        var progress = context.Host.Progress is { } writer ? new BackupCommand.ProgressLine(writer) : null;
        var restoreProgress = new RestoreCommand.ProgressRenderer(context.Host.Error);
        var warnings = new List<RunWarning>();
        RunInfo? started = null;
        RunInfo? ended = null;
        VerifyReport? verify = null;
        ForgetReport? forget = null;
        PruneReport? prune = null;
        var canceller = cancelRunOnInterrupt ? new RunCanceller(client, cancellationToken) : null;
        try
        {
            var readToken = cancelRunOnInterrupt ? CancellationToken.None : cancellationToken;
            while (await events.MoveNext(readToken).ConfigureAwait(false))
            {
                var next = events.Current;
                switch (next.EventCase)
                {
                    case RunEvent.EventOneofCase.Started:
                        started = next.Started;
                        canceller?.Started(started.Id);
                        if (progress is not null)
                        {
                            await context.Host.Progress!.WriteLineAsync($"Run {started.Id[..8]} in the service").ConfigureAwait(false);
                        }

                        break;
                    case RunEvent.EventOneofCase.Progress:
                        progress?.Report(ToCore(next.Progress));
                        break;
                    case RunEvent.EventOneofCase.RestoreProgress:
                        restoreProgress.Report(ToCore(next.RestoreProgress));
                        break;
                    case RunEvent.EventOneofCase.Warning:
                        warnings.Add(ToCore(next.Warning));
                        break;
                    case RunEvent.EventOneofCase.Ended:
                        ended = next.Ended;
                        break;
                    case RunEvent.EventOneofCase.Verify:
                        verify = next.Verify;
                        break;
                    case RunEvent.EventOneofCase.Forget:
                        forget = next.Forget;
                        break;
                    case RunEvent.EventOneofCase.Prune:
                        prune = next.Prune;
                        break;
                }
            }
        }
        catch (Exception ex) when (!cancelRunOnInterrupt && cancellationToken.IsCancellationRequested && ex is RpcException or OperationCanceledException)
        {
            throw new CliException(
                ExitCode.Cancelled,
                started is null ? "Cancelled." : $"Stopped watching run {started.Id[..8]}; it goes on in the service.");
        }
        catch (RpcException ex) when (started is not null && ex.StatusCode is StatusCode.Unavailable or StatusCode.Internal or StatusCode.Cancelled)
        {
            throw new CliException(
                ExitCode.Failure,
                $"Lost the connection to the service while following run {started.Id[..8]}; it may still be in progress. See: shadow-backup runs show {started.Id[..8]}");
        }
        finally
        {
            progress?.Complete();
            canceller?.Dispose();
        }

        return ended is null
            ? throw new CliException(ExitCode.Failure, "The service ended the run's feed without saying how the run ended.")
            : new FollowedRun(ended, warnings) { Verify = verify, Forget = forget, Prune = prune };
    }

    /// <summary>
    /// Writes how a backup run ended exactly as an in-process backup does (warnings, the snapshot, the summary line)
    /// and returns the M1 exit code. A run that ended before it began backing up writes only its error.
    /// </summary>
    public static async Task<ExitCode> WriteBackupResultAsync(CommandContext context, FollowedRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var info = run.Run;
        if (info.Summary is null || info.Status == RunStatus.Interrupted)
        {
            // Ended before the backup began (an unknown source, an unreachable repository): only why, as in M1.
            return await WriteEndAsync(context, run).ConfigureAwait(false);
        }

        var outcome = OutcomeOf(info.Status);

        var summary = info.Summary;
        var result = new BackupResult(
            outcome,
            info.SnapshotId.Length > 0 ? info.SnapshotId : null,
            new BackupSummary(summary.Files, summary.Dirs, summary.BytesRead, summary.BytesAdded, (int)summary.Warnings, summary.Duration?.ToTimeSpan() ?? TimeSpan.Zero),
            run.Warnings)
        {
            Error = info.Error.Length > 0 ? info.Error : null,
        };
        return await BackupCommand.WriteResultAsync(context, result).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes how a restore run ended exactly as an in-process restore does (warnings, what was restored where, the
    /// summary line) and returns the M1 exit code. A run that ended before it began restoring writes only its error.
    /// </summary>
    public static async Task<ExitCode> WriteRestoreResultAsync(CommandContext context, FollowedRun run, string target)
    {
        ArgumentNullException.ThrowIfNull(run);
        var info = run.Run;
        if (await WroteInterruptedAsync(context, run).ConfigureAwait(false))
        {
            return ExitCode.Failure;
        }

        if (info.RestoreSummary is not { } summary)
        {
            // Ended before the restore began (a missing path, a target it may not write to): only why, as in M1.
            await context.WriteWarningsAsync(run.Warnings).ConfigureAwait(false);
            return await context.ExitCodeForAsync(OutcomeOf(info), info.Error).ConfigureAwait(false);
        }

        var result = new RestoreResult(
            OutcomeOf(info),
            info.SnapshotId,
            new RestoreSummary(summary.Files, summary.Dirs, summary.BytesWritten, summary.Duration?.ToTimeSpan() ?? TimeSpan.Zero)
            {
                FilesSkipped = summary.FilesSkipped,
                FilesFailed = summary.FilesFailed,
            },
            run.Warnings);
        return await RestoreCommand.WriteResultAsync(context, result, target).ConfigureAwait(false);
    }

    /// <summary>For a run the service stopped under: writes its warnings and why, and returns <see langword="true"/>.</summary>
    private static async Task<bool> WroteInterruptedAsync(CommandContext context, FollowedRun run)
    {
        if (run.Run.Status != RunStatus.Interrupted)
        {
            return false;
        }

        await context.WriteWarningsAsync(run.Warnings).ConfigureAwait(false);
        await context.Host.Error.WriteLineAsync($"error: The run was interrupted: {run.Run.Error}").ConfigureAwait(false);
        return true;
    }

    private static RunOutcome OutcomeOf(RunInfo info) => info.Status switch
    {
        RunStatus.Succeeded => RunOutcome.Succeeded,
        RunStatus.CompletedWithWarnings => RunOutcome.CompletedWithWarnings,
        RunStatus.Cancelled => RunOutcome.Cancelled,
        _ => RunOutcome.Failed,
    };

    private static CoreRestoreProgress ToCore(Contracts.RestoreProgress progress) =>
        new(progress.FilesTotal, progress.BytesTotal, progress.FilesDone, progress.BytesDone, progress.CurrentPath.Length > 0 ? progress.CurrentPath : null);

    private static CoreProgress ToCore(Contracts.BackupProgress progress) =>
        new(progress.Files, progress.Dirs, progress.BytesRead, progress.BytesReused, progress.CurrentPath.Length > 0 ? progress.CurrentPath : null);

    private static RunWarning ToCore(ContractWarning warning) =>
        new(warning.Path.Length > 0 ? warning.Path : null, warning.Message);

    /// <summary>Cancels the run in the service on Ctrl+C, also when Ctrl+C comes before the run's ID is known.</summary>
    private sealed class RunCanceller : IDisposable
    {
        private readonly Lock _lock = new();
        private readonly Contracts.Runs.RunsClient _client;
        private readonly CancellationTokenRegistration _registration;
        private string? _runId;
        private bool _requested;

        public RunCanceller(Contracts.Runs.RunsClient client, CancellationToken interrupt)
        {
            _client = client;
            _registration = interrupt.Register(() =>
            {
                lock (_lock)
                {
                    _requested = true;
                }

                Send();
            });
        }

        public void Started(string runId)
        {
            lock (_lock)
            {
                _runId = runId;
            }

            Send();
        }

        public void Dispose() => _registration.Dispose();

        private void Send()
        {
            string runId;
            lock (_lock)
            {
                if (!_requested || _runId is null)
                {
                    return;
                }

                runId = _runId;
                _runId = null;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await _client.CancelAsync(new CancelRunRequest { RunId = runId }).ConfigureAwait(false);
                }
                catch (RpcException)
                {
                    // The run ended in between, or the service went away: the feed says how it ended.
                }
            });
        }
    }
}

/// <summary>How a followed run ended, with every warning it recorded and the report of a verify, forget or prune.</summary>
internal sealed record FollowedRun(RunInfo Run, IReadOnlyList<RunWarning> Warnings)
{
    public VerifyReport? Verify { get; init; }

    public ForgetReport? Forget { get; init; }

    public PruneReport? Prune { get; init; }
}
