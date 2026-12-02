using System.CommandLine;
using System.Diagnostics;
using System.Globalization;

using Microsoft.Extensions.Logging;

using ShadowBackup.Contracts;
using ShadowBackup.Windows;

using BackupProgress = ShadowBackup.BackupProgress;
using BackupRequest = ShadowBackup.BackupRequest;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>backup</c>: store one or more folders or files as a new Snapshot.</summary>
internal static partial class BackupCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var sources = new Argument<string[]>("sources")
        {
            Description = "Folders or files to back up. Each becomes a top-level entry of the snapshot, named after its last path segment.",
            Arity = ArgumentArity.OneOrMore,
        };
        var tags = new Option<string[]>("--tag")
        {
            Description = "A label to store with the snapshot. Repeat for several.",
            AllowMultipleArgumentsPerToken = false,
        };
        var excludes = new Option<string[]>("--exclude", "-e")
        {
            Description = "A path pattern never to back up, e.g. '**/node_modules' or '*.tmp' (case-insensitive; * within a segment, ** across segments). Repeat for several.",
            AllowMultipleArgumentsPerToken = false,
        };
        var forceReread = new Option<bool>("--force-reread")
        {
            Description = "Read every file, even those unchanged since the previous snapshot of the same sources.",
        };
        var includeCloudOnly = new Option<bool>("--include-cloud-only-files")
        {
            Description = "Also back up cloud files that are not stored on this PC (OneDrive, Dropbox...), which downloads them. Without it they are skipped with a warning.",
        };
        var plan = new Option<string?>("--plan")
        {
            Description = "The plan this backup runs for, recorded in the snapshot. Its parent is the latest snapshot of the same plan. With a registered repository it names one of your saved plans ('plan run' backs up the plan's own sources).",
        };
        var command = new Command("backup", "Back up folders or files into a new snapshot.") { sources, tags, excludes, forceReread, includeCloudOnly, plan };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var planName = context.ParseResult.GetValue(plan);
            var request = new BackupRequest(context.ParseResult.GetValue(sources) ?? [])
            {
                Tags = context.ParseResult.GetValue(tags) ?? [],
                Excludes = context.ParseResult.GetValue(excludes) ?? [],
                ForceReread = context.ParseResult.GetValue(forceReread),
                IncludeCloudOnlyFiles = context.ParseResult.GetValue(includeCloudOnly),
            };

            // The service backs up, as a run with history, unless --offline; --plan then names a plan saved in the service.
            if (await context.ResolveServiceRepositoryAsync(cancellationToken).ConfigureAwait(false) is { } registered)
            {
                return await BackupInServiceAsync(context, registered, request, planName, cancellationToken).ConfigureAwait(false);
            }

            request = request with { Plan = planName is null ? null : PlanNamed(planName) };

            using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
            BackupResult result;
            var progress = context.Host.Progress is { } writer ? new ProgressLine(writer) : null;
            try
            {
                // Elevated: one shadow copy set for all sources, deleted when the run ends; if VSS fails, live files and a
                // warning. Not elevated VSS cannot work, so live files without trying, exactly as in M1.
                result = context.Host.ShadowCopies is { } shadowCopies && CanTakeShadowCopies()
                    ? await ShadowCopySources.BackupAsync(repository, shadowCopies, request, progress, cancellationToken).ConfigureAwait(false)
                    : await repository.BackupAsync(request, progress, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                progress?.Complete();
            }

            return await WriteResultAsync(context, result).ConfigureAwait(false);
        });
        return command;
    }

    /// <summary>
    /// Whether this process may take VSS shadow copies: elevated, as an administrator or a backup operator. IsInRole
    /// checks enabled groups only, so a non-elevated administrator (whose Administrators group is deny-only) may not.
    /// </summary>
    private static bool CanTakeShadowCopies()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)
            || principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.BackupOperator);
    }

    /// <summary>
    /// Writes how a backup ended (its warnings, the snapshot and the summary line) and returns its exit code. In-process
    /// and service backups write exactly the same.
    /// </summary>
    internal static async Task<ExitCode> WriteResultAsync(CommandContext context, BackupResult result)
    {
        LogBackupEnded(context.Logger, result.Outcome, result.SnapshotId, result.Summary.BytesRead, result.Summary.BytesAdded);
        await context.WriteWarningsAsync(result.Warnings).ConfigureAwait(false);

        var summary = result.Summary;
        if (result.SnapshotId is { } snapshotId)
        {
            await context.Host.Output.WriteLineAsync($"Snapshot {snapshotId} saved").ConfigureAwait(false);
        }

        await context.Host.Output.WriteLineAsync(
            $"Files: {summary.Files}  Folders: {summary.Dirs}  Read: {Bytes(summary.BytesRead)}  Added: {Bytes(summary.BytesAdded)}  " +
            $"Warnings: {summary.Warnings}  Duration: {summary.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s").ConfigureAwait(false);
        return await context.ExitCodeForAsync(result.Outcome, $"The backup failed and no snapshot was saved: {result.Error}").ConfigureAwait(false);
    }

    /// <summary>
    /// Starts the backup in the service and follows it to the end; Ctrl+C cancels the run in the service. Sources are
    /// sent fully qualified: the service does not share this process's current folder.
    /// </summary>
    private static async Task<ExitCode> BackupInServiceAsync(
        CommandContext context, string repository, BackupRequest request, string? plan, CancellationToken cancellationToken)
    {
        var start = new StartBackupRequest
        {
            Repository = repository,
            ForceReread = request.ForceReread,
            IncludeCloudOnlyFiles = request.IncludeCloudOnlyFiles,
            Plan = plan ?? string.Empty,
            LockWaitSeconds = (uint)context.LockWaitSeconds,
        };
        start.Sources.AddRange(request.Sources.Select(Path.GetFullPath));
        start.Tags.AddRange(request.Tags);
        start.Excludes.AddRange(request.Excludes);

        using var channel = context.CreateServiceChannel();
        var client = new Contracts.Runs.RunsClient(channel);

        // The call is not tied to Ctrl+C: the feed is read until the service says how the (cancelled) run ended.
        using var call = client.Backup(start, cancellationToken: CancellationToken.None);
        var run = await RunFeed.FollowAsync(context, client, call.ResponseStream, cancelRunOnInterrupt: true, cancellationToken).ConfigureAwait(false);
        return await RunFeed.WriteBackupResultAsync(context, run).ConfigureAwait(false);
    }

    /// <summary>
    /// A backup run in-process (a repository folder, no service) has no saved plans, so a plan is identified by its
    /// name: the ID is derived from the name, case-insensitively, and so is the same on every run and every machine.
    /// </summary>
    internal static SnapshotPlan PlanNamed(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
        {
            throw CliException.Usage("--plan must not be empty.");
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("shadow-backup plan:" + trimmed.ToUpperInvariant()));
        return new SnapshotPlan(new Guid(hash.AsSpan(0, 16)), trimmed);
    }

    /// <summary>Human-readable binary size, e.g. <c>1.5 MiB</c>.</summary>
    internal static string Bytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    /// <summary>One self-overwriting terminal line, redrawn at most every 200 ms; the final state is always drawn.</summary>
    internal sealed class ProgressLine(TextWriter writer) : IProgress<BackupProgress>
    {
        private const int Width = 100;
        private readonly Stopwatch _sinceDraw = new();
        private BackupProgress? _last;

        public void Report(BackupProgress value)
        {
            _last = value;
            if (!_sinceDraw.IsRunning || _sinceDraw.ElapsedMilliseconds >= 200)
            {
                Draw(value);
            }
        }

        public void Complete()
        {
            if (_last is { } last)
            {
                Draw(last with { CurrentPath = null });
                writer.WriteLine();
                writer.Flush();
            }
        }

        private void Draw(BackupProgress value)
        {
            _sinceDraw.Restart();
            var line = $"{value.Files} files, {value.Dirs} folders, read {Bytes(value.BytesRead)}, unchanged {Bytes(value.BytesReused)}";
            if (value.CurrentPath is { } path)
            {
                var room = Width - line.Length - 2;
                if (room > 4)
                {
                    line += "  " + (path.Length <= room ? path : string.Concat("...", path.AsSpan(path.Length - (room - 3))));
                }
            }

            writer.Write("\r" + line.PadRight(Width));
            writer.Flush();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Backup ended {Outcome} with snapshot {SnapshotId}; read {BytesRead} bytes, added {BytesAdded} bytes")]
    private static partial void LogBackupEnded(ILogger logger, RunOutcome outcome, string? snapshotId, long bytesRead, long bytesAdded);
}
