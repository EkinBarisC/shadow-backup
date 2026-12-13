using System.CommandLine;
using System.Diagnostics;

using Microsoft.Extensions.Logging;

using ShadowBackup.Contracts;

using RestoreProgress = ShadowBackup.RestoreProgress;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>restore</c>: write a Snapshot, or selected paths of it, into a target folder.</summary>
internal static partial class RestoreCommand
{
    private const string ConflictHint = "Use --conflict skip, overwrite or keep-both.";

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(1);

    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var snapshot = new Argument<string>("snapshot")
        {
            Description = "The snapshot ID, or a prefix of it that matches exactly one snapshot.",
        };
        var target = new Option<string>("--target", "-t")
        {
            Description = "The folder to restore into. Without --conflict it must be empty or not exist yet.",
            Required = true,
        };
        var paths = new Option<string[]>("--path", "-p")
        {
            Description = "A file or folder within the snapshot to restore, e.g. Documents/report.docx. Repeat for more. Default: everything.",
        };
        var conflict = new Option<string>("--conflict")
        {
            Description = "What to do with files that already exist in the target: skip, overwrite or keep-both (restore under a new name).",
        };
        conflict.AcceptOnlyFromAmong("skip", "overwrite", "keep-both");
        var restoreAcls = new Option<bool>("--restore-acls")
        {
            Description = "Also apply each file's and folder's stored permissions (owner, group and ACL). Off by default, so restored files "
                + "are usable on another PC or account. Through the service it needs an administrator (an elevated prompt); offline, "
                + "setting another account as owner needs an elevated prompt.",
        };
        var command = new Command("restore", "Restore a snapshot, or selected files and folders of it.") { snapshot, target, paths, conflict, restoreAcls };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var request = new RestoreRequest(context.ParseResult.GetValue(snapshot)!, context.ParseResult.GetValue(target)!)
            {
                Paths = context.ParseResult.GetValue(paths) ?? [],
                Conflicts = context.ParseResult.GetValue(conflict) switch
                {
                    "skip" => ConflictPolicy.Skip,
                    "overwrite" => ConflictPolicy.Overwrite,
                    "keep-both" => ConflictPolicy.KeepBoth,
                    _ => null,
                },
                RestoreSecurityDescriptors = context.ParseResult.GetValue(restoreAcls),
            };

            // Unless --offline, the repository is restored by the service, as a run with history that writes as this account.
            if (await context.ResolveServiceRepositoryAsync(cancellationToken).ConfigureAwait(false) is { } registered)
            {
                return await RestoreInServiceAsync(context, registered, request, cancellationToken).ConfigureAwait(false);
            }

            using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
            RestoreResult result;
            try
            {
                result = await repository.RestoreAsync(request, new ProgressRenderer(context.Host.Progress), cancellationToken).ConfigureAwait(false);
            }
            catch (RepositoryException ex) when (ex.Error == RepositoryError.TargetNotEmpty && request.Conflicts is null)
            {
                throw new CliException(ExitCode.Failure, $"{ex.Message} {ConflictHint}");
            }

            return await WriteResultAsync(context, result, request.TargetPath).ConfigureAwait(false);
        });
        return command;
    }

    /// <summary>
    /// Writes how a restore ended (its warnings, what was restored where, the summary line) and returns its exit code.
    /// In-process and service restores write exactly the same.
    /// </summary>
    internal static async Task<ExitCode> WriteResultAsync(CommandContext context, RestoreResult result, string targetPath)
    {
        LogRestored(context.Logger, result.SnapshotId, targetPath, result.Outcome, result.Summary.BytesWritten);
        foreach (var warning in result.Warnings)
        {
            await context.Host.Error.WriteLineAsync($"warning: {warning.Path ?? "(snapshot root)"}: {warning.Message}").ConfigureAwait(false);
        }

        var summary = result.Summary;
        var verb = result.Outcome == RunOutcome.Cancelled ? "Partly restored" : "Restored";
        await context.Host.Output.WriteLineAsync($"{verb} snapshot {result.SnapshotId} to {targetPath}").ConfigureAwait(false);
        await context.Host.Output.WriteLineAsync(
            $"Files: {summary.Files}  Folders: {summary.Dirs}  Written: {BackupCommand.Bytes(summary.BytesWritten)}"
            + $"  Skipped: {summary.FilesSkipped}  Kept both: {summary.FilesKeptBoth}  Failed: {summary.FilesFailed}").ConfigureAwait(false);
        switch (result.Outcome)
        {
            case RunOutcome.Succeeded:
                return ExitCode.Success;
            case RunOutcome.CompletedWithWarnings:
                return ExitCode.CompletedWithWarnings;
            case RunOutcome.Cancelled:
                await context.Host.Error.WriteLineAsync("error: Cancelled.").ConfigureAwait(false);
                return ExitCode.Cancelled;
            default:
                await context.Host.Error.WriteLineAsync(
                    $"error: {summary.FilesFailed} file(s) or folder(s) could not be restored because their data in the repository is damaged.")
                    .ConfigureAwait(false);
                return ExitCode.Failure;
        }
    }

    /// <summary>
    /// Starts the restore in the service and follows it to the end; Ctrl+C cancels the run in the service. The target is
    /// sent fully qualified (the service does not share this process's current folder), and a target that is not empty
    /// is refused here first, with the M1 message, when no conflict policy is given.
    /// </summary>
    private static async Task<ExitCode> RestoreInServiceAsync(CommandContext context, string repository, RestoreRequest request, CancellationToken cancellationToken)
    {
        var target = Path.GetFullPath(request.TargetPath);
        if (request.Conflicts is null && (Directory.Exists(target) ? Directory.EnumerateFileSystemEntries(target).Any() : File.Exists(target)))
        {
            throw new CliException(
                ExitCode.Failure,
                $"The restore target '{request.TargetPath}' is not an empty folder. Choose a conflict policy to restore into it. {ConflictHint}");
        }

        var start = new StartRestoreRequest
        {
            Repository = repository,
            Snapshot = request.SnapshotId,
            Target = target,
            Conflicts = request.Conflicts switch
            {
                ConflictPolicy.Skip => RestoreConflictPolicy.Skip,
                ConflictPolicy.Overwrite => RestoreConflictPolicy.Overwrite,
                ConflictPolicy.KeepBoth => RestoreConflictPolicy.KeepBoth,
                _ => RestoreConflictPolicy.Unspecified,
            },
            RestoreSecurityDescriptors = request.RestoreSecurityDescriptors,
            LockWaitSeconds = (uint)context.LockWaitSeconds,
        };
        start.Paths.AddRange(request.Paths);

        using var channel = context.CreateServiceChannel();
        var client = new Contracts.Runs.RunsClient(channel);

        // The call is not tied to Ctrl+C: the feed is read until the service says how the (cancelled) run ended.
        using var call = client.Restore(start, cancellationToken: CancellationToken.None);
        var run = await RunFeed.FollowAsync(context, client, call.ResponseStream, cancelRunOnInterrupt: true, cancellationToken).ConfigureAwait(false);
        return await RunFeed.WriteResultAsync(context, run, request.TargetPath).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Restored snapshot {SnapshotId} to {TargetPath}: {Outcome} ({BytesWritten} bytes)")]
    private static partial void LogRestored(ILogger logger, string snapshotId, string targetPath, RunOutcome outcome, long bytesWritten);

    /// <summary>
    /// Writes a progress line to <paramref name="progress"/> (the terminal, <see cref="CliHost.Progress"/>) at most once
    /// per <see cref="ProgressInterval"/>; nothing when nobody watches (redirected, scripts), so the output does not
    /// depend on how long the restore took.
    /// </summary>
    internal sealed class ProgressRenderer(TextWriter? progress) : IProgress<RestoreProgress>
    {
        private readonly Stopwatch _sinceLast = Stopwatch.StartNew();

        public void Report(RestoreProgress value)
        {
            if (progress is null || _sinceLast.Elapsed < ProgressInterval)
            {
                return;
            }

            _sinceLast.Restart();
            progress.WriteLine(
                $"Restoring: {value.FilesDone}/{value.FilesTotal} files, "
                + $"{BackupCommand.Bytes(value.BytesDone)} of {BackupCommand.Bytes(value.BytesTotal)}");
        }
    }
}
