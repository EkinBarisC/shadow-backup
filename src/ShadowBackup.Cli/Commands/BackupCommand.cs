using System.CommandLine;
using System.Diagnostics;
using System.Globalization;

using Microsoft.Extensions.Logging;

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
        var plan = new Option<string?>("--plan")
        {
            Description = "The plan this backup runs for, recorded in the snapshot. Its parent is the latest snapshot of the same plan.",
        };
        var command = new Command("backup", "Back up folders or files into a new snapshot.") { sources, tags, excludes, forceReread, plan };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
            var request = new BackupRequest(context.ParseResult.GetValue(sources) ?? [])
            {
                Tags = context.ParseResult.GetValue(tags) ?? [],
                Excludes = context.ParseResult.GetValue(excludes) ?? [],
                ForceReread = context.ParseResult.GetValue(forceReread),
                Plan = context.ParseResult.GetValue(plan) is { } name ? PlanNamed(name) : null,
            };

            BackupResult result;
            var progress = context.Host.Progress is { } writer ? new ProgressLine(writer) : null;
            try
            {
                result = await repository.BackupAsync(request, progress, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                progress?.Complete();
            }

            LogBackupEnded(context.Logger, result.Outcome, result.SnapshotId, result.Summary.BytesRead, result.Summary.BytesAdded);
            foreach (var warning in result.Warnings)
            {
                await context.Host.Error.WriteLineAsync($"warning: {warning.Path}: {warning.Message}").ConfigureAwait(false);
            }

            var summary = result.Summary;
            if (result.SnapshotId is { } snapshotId)
            {
                await context.Host.Output.WriteLineAsync($"Snapshot {snapshotId} saved").ConfigureAwait(false);
            }

            await context.Host.Output.WriteLineAsync(
                $"Files: {summary.Files}  Folders: {summary.Dirs}  Read: {Bytes(summary.BytesRead)}  Added: {Bytes(summary.BytesAdded)}  " +
                $"Warnings: {summary.Warnings}  Duration: {summary.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s").ConfigureAwait(false);
            switch (result.Outcome)
            {
                case RunOutcome.Succeeded:
                    return ExitCode.Success;
                case RunOutcome.CompletedWithWarnings:
                    return ExitCode.CompletedWithWarnings;
                case RunOutcome.Cancelled:
                    await context.Host.Error.WriteLineAsync("error: Cancelled. No snapshot was saved.").ConfigureAwait(false);
                    return ExitCode.Cancelled;
                default:
                    await context.Host.Error.WriteLineAsync($"error: The backup failed and no snapshot was saved: {result.Error}").ConfigureAwait(false);
                    return ExitCode.Failure;
            }
        });
        return command;
    }

    /// <summary>
    /// The CLI has no stored plans (they arrive with the service), so a plan is identified by its name: the ID is derived
    /// from the name, case-insensitively, and so is the same on every run and every machine.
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
    private sealed class ProgressLine(TextWriter writer) : IProgress<BackupProgress>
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
