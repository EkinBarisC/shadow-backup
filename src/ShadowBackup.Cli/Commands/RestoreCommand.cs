using System.CommandLine;
using System.Diagnostics;

using Microsoft.Extensions.Logging;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>restore</c>: write a Snapshot, or selected paths of it, into a target folder.</summary>
internal static partial class RestoreCommand
{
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
                + "are usable on another PC or account. Setting another account as owner needs an elevated prompt.",
        };
        var command = new Command("restore", "Restore a snapshot, or selected files and folders of it.") { snapshot, target, paths, conflict, restoreAcls };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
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

            RestoreResult result;
            try
            {
                result = await repository.RestoreAsync(request, new ProgressRenderer(context.Host.Error), cancellationToken).ConfigureAwait(false);
            }
            catch (RepositoryException ex) when (ex.Error == RepositoryError.TargetNotEmpty && request.Conflicts is null)
            {
                throw new CliException(ExitCode.Failure, $"{ex.Message} Use --conflict skip, overwrite or keep-both.");
            }

            LogRestored(context.Logger, result.SnapshotId, request.TargetPath, result.Outcome, result.Summary.BytesWritten);
            foreach (var warning in result.Warnings)
            {
                await context.Host.Error.WriteLineAsync($"warning: {warning.Path ?? "(snapshot root)"}: {warning.Message}").ConfigureAwait(false);
            }

            var summary = result.Summary;
            var verb = result.Outcome == RunOutcome.Cancelled ? "Partly restored" : "Restored";
            await context.Host.Output.WriteLineAsync($"{verb} snapshot {result.SnapshotId} to {request.TargetPath}").ConfigureAwait(false);
            await context.Host.Output.WriteLineAsync(
                $"Files: {summary.Files}  Folders: {summary.Dirs}  Written: {BackupCommand.Bytes(summary.BytesWritten)}"
                + $"  Skipped: {summary.FilesSkipped}  Failed: {summary.FilesFailed}").ConfigureAwait(false);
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
        });
        return command;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Restored snapshot {SnapshotId} to {TargetPath}: {Outcome} ({BytesWritten} bytes)")]
    private static partial void LogRestored(ILogger logger, string snapshotId, string targetPath, RunOutcome outcome, long bytesWritten);

    /// <summary>Writes a progress line to stderr at most once per <see cref="ProgressInterval"/>.</summary>
    private sealed class ProgressRenderer(TextWriter error) : IProgress<RestoreProgress>
    {
        private readonly Stopwatch _sinceLast = Stopwatch.StartNew();

        public void Report(RestoreProgress value)
        {
            if (_sinceLast.Elapsed < ProgressInterval)
            {
                return;
            }

            _sinceLast.Restart();
            error.WriteLine(
                $"Restoring: {value.FilesDone}/{value.FilesTotal} files, "
                + $"{BackupCommand.Bytes(value.BytesDone)} of {BackupCommand.Bytes(value.BytesTotal)}");
        }
    }
}
