using System.CommandLine;
using System.Globalization;
using System.Text.Json;

using Google.Protobuf.Collections;

using Grpc.Core;

using ShadowBackup.Contracts;

namespace ShadowBackup.Cli.Commands;

/// <summary>
/// <c>runs</c>: the service's run history (outcome, summary, duration); <c>runs show</c> one run with every warning;
/// <c>runs attach</c> follows a run in progress; <c>runs cancel</c> stops one. A standard user sees only their own runs.
/// </summary>
internal static class RunsCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var json = JsonOption();
        var limit = new Option<int>("--limit")
        {
            Description = "Show at most this many runs, newest first.",
            DefaultValueFactory = _ => 50,
        };
        var plan = new Option<string>("--plan") { Description = "Only the runs of this plan (its name or ID)." };
        var repository = new Option<string>("--repo") { Description = "Only the runs into this repository (its name or ID)." };
        var kinds = new Option<string[]>("--kind")
        {
            Description = "Only runs of this kind: backup, restore, verify, forget, prune, changePassword or newRecoveryKey. Repeat for several.",
            AllowMultipleArgumentsPerToken = false,
        };
        var statuses = new Option<string[]>("--status")
        {
            Description = "Only runs with this status: running, succeeded, completedWithWarnings, failed, cancelled, interrupted or skipped. Repeat for several.",
            AllowMultipleArgumentsPerToken = false,
        };
        var from = new Option<string>("--from") { Description = "Only runs that started at or after this date or time (local unless it gives an offset)." };
        var to = new Option<string>("--to") { Description = "Only runs that started before this date or time (local unless it gives an offset)." };
        var command = new Command("runs", "List the service's run history, newest first: outcome, summary and duration.")
        {
            json, limit, plan, repository, kinds, statuses, from, to, Show(host, globals), Attach(host, globals), Cancel(host, globals),
        };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var parsed = context.ParseResult;
            var count = parsed.GetValue(limit);
            if (count < 1)
            {
                throw CliException.Usage("--limit must be at least 1.");
            }

            var request = new ListRunsRequest
            {
                Limit = (uint)count,
                Plan = parsed.GetValue(plan) ?? string.Empty,
                Repository = parsed.GetValue(repository) ?? string.Empty,
                From = TimeOption(parsed.GetValue(from), "--from"),
                To = TimeOption(parsed.GetValue(to), "--to"),
            };
            request.Kinds.AddRange((parsed.GetValue(kinds) ?? []).Select(ParseKind));
            request.Outcomes.AddRange((parsed.GetValue(statuses) ?? []).Select(ParseStatus));

            using var channel = context.CreateServiceChannel();
            var reply = await new Contracts.Runs.RunsClient(channel).ListAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (context.ParseResult.GetValue(json))
            {
                await context.Host.Output.WriteLineAsync(CliJson.Write(writer =>
                {
                    writer.WriteStartArray();
                    foreach (var run in reply.Runs)
                    {
                        WriteRun(writer, run, warnings: null);
                    }

                    writer.WriteEndArray();
                })).ConfigureAwait(false);
            }
            else
            {
                await WriteTableAsync(context.Host.Output, reply.Runs).ConfigureAwait(false);
            }

            return ExitCode.Success;
        });
        return command;
    }

    private static Command Show(CliHost host, GlobalOptions globals)
    {
        var run = RunArgument();
        var json = JsonOption();
        var command = new Command("show", "Show one run with every warning it recorded.") { run, json };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new Contracts.Runs.RunsClient(channel).GetAsync(
                new GetRunRequest { RunId = context.ParseResult.GetValue(run)! }, cancellationToken: cancellationToken).ConfigureAwait(false);

            var output = context.Host.Output;
            if (context.ParseResult.GetValue(json))
            {
                await output.WriteLineAsync(CliJson.Write(writer => WriteRun(writer, reply.Run, reply.Warnings))).ConfigureAwait(false);
                return ExitCode.Success;
            }

            var info = reply.Run;
            await output.WriteLineAsync($"Run:        {info.Id}").ConfigureAwait(false);
            await output.WriteLineAsync($"Kind:       {KindName(info.Kind)} ({info.Trigger})").ConfigureAwait(false);
            await output.WriteLineAsync($"Status:     {StatusText(info.Status)}").ConfigureAwait(false);
            await output.WriteLineAsync($"Repository: {info.RepositoryName}").ConfigureAwait(false);
            if (info.PlanName.Length > 0)
            {
                await output.WriteLineAsync($"Plan:       {info.PlanName}").ConfigureAwait(false);
            }

            if (info.Kind == RunKind.Restore)
            {
                await output.WriteLineAsync($"Target:     {info.Target}").ConfigureAwait(false);
                await output.WriteLineAsync($"Paths:      {(info.Sources.Count == 0 ? "everything" : string.Join(", ", info.Sources))}").ConfigureAwait(false);
            }
            else if (info.Sources.Count > 0)
            {
                await output.WriteLineAsync($"Sources:    {string.Join(", ", info.Sources)}").ConfigureAwait(false);
            }

            await output.WriteLineAsync($"Started:    {LocalTime(info.StartedAt.ToDateTimeOffset())}").ConfigureAwait(false);
            if (info.EndedAt is { } ended)
            {
                await output.WriteLineAsync($"Ended:      {LocalTime(ended.ToDateTimeOffset())}").ConfigureAwait(false);
            }

            await output.WriteLineAsync($"Duration:   {DurationText(info)}").ConfigureAwait(false);
            if (info.SnapshotId.Length > 0)
            {
                await output.WriteLineAsync($"Snapshot:   {info.SnapshotId}").ConfigureAwait(false);
            }

            await output.WriteLineAsync($"Summary:    {SummaryText(info)}").ConfigureAwait(false);
            if (info.Error.Length > 0)
            {
                await output.WriteLineAsync($"Error:      {info.Error}").ConfigureAwait(false);
            }

            await output.WriteLineAsync(reply.Warnings.Count == 1 ? "1 warning" : $"{reply.Warnings.Count} warnings").ConfigureAwait(false);
            foreach (var warning in reply.Warnings)
            {
                await output.WriteLineAsync(warning.Path.Length == 0 ? $"  {warning.Message}" : $"  {warning.Path}: {warning.Message}").ConfigureAwait(false);
            }

            return ExitCode.Success;
        });
        return command;
    }

    private static Command Attach(CliHost host, GlobalOptions globals)
    {
        var run = RunArgument();
        var command = new Command(
            "attach",
            "Follow a run in progress (for example one another prompt started) until it ends, with live progress. Ctrl+C stops watching; the run goes on.")
        {
            run,
        };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var runId = context.ParseResult.GetValue(run)!;
            try
            {
                using var channel = context.CreateServiceChannel();
                var client = new Contracts.Runs.RunsClient(channel);
                using var call = client.Attach(new AttachRunRequest { RunId = runId }, cancellationToken: cancellationToken);
                var followed = await RunFeed.FollowAsync(context, client, call.ResponseStream, cancelRunOnInterrupt: false, cancellationToken).ConfigureAwait(false);
                return await RunFeed.WriteResultAsync(context, followed).ConfigureAwait(false);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is RpcException or OperationCanceledException)
            {
                // Ctrl+C before the service named the run (still connecting): attaching never cancels a run, so this
                // only stops watching, as later; "Cancelled." would read as if the run were.
                throw new CliException(ExitCode.Cancelled, $"Stopped watching run {runId[..Math.Min(8, runId.Length)]}; attaching does not cancel it.");
            }
        });
        return command;
    }

    private static Command Cancel(CliHost host, GlobalOptions globals)
    {
        var run = RunArgument();
        var command = new Command("cancel", "Cancel a run in progress. A cancelled backup leaves no snapshot; the next one reuses the data it stored.") { run };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new Contracts.Runs.RunsClient(channel).CancelAsync(
                new CancelRunRequest { RunId = context.ParseResult.GetValue(run)! }, cancellationToken: cancellationToken).ConfigureAwait(false);

            await context.Host.Output.WriteLineAsync($"Cancelling run {reply.Run.Id[..8]}.").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static readonly RunKind[] Kinds =
        [RunKind.Backup, RunKind.Restore, RunKind.Verify, RunKind.Forget, RunKind.Prune, RunKind.ChangePassword, RunKind.NewRecoveryKey];

    private static readonly RunStatus[] Statuses =
    [
        RunStatus.Running, RunStatus.Succeeded, RunStatus.CompletedWithWarnings, RunStatus.Failed, RunStatus.Cancelled,
        RunStatus.Interrupted, RunStatus.Skipped,
    ];

    /// <summary>A <c>--kind</c> value: a kind's JSON name, ignoring case.</summary>
    private static RunKind ParseKind(string name) =>
        Kinds.FirstOrDefault(kind => string.Equals(KindName(kind), name, StringComparison.OrdinalIgnoreCase)) is var kind and not RunKind.Unspecified
            ? kind
            : throw CliException.Usage($"Unknown --kind '{name}'; use {string.Join(", ", Kinds.Select(KindName))}.");

    /// <summary>A <c>--status</c> value: a status's JSON name, ignoring case.</summary>
    private static RunStatus ParseStatus(string name) =>
        Statuses.FirstOrDefault(status => string.Equals(StatusName(status), name, StringComparison.OrdinalIgnoreCase)) is var status and not RunStatus.Unspecified
            ? status
            : throw CliException.Usage($"Unknown --status '{name}'; use {string.Join(", ", Statuses.Select(StatusName))}.");

    /// <summary>A <c>--from</c> or <c>--to</c> value: a date or date and time, local unless it gives an offset; unset when not given.</summary>
    private static Google.Protobuf.WellKnownTypes.Timestamp? TimeOption(string? text, string option)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time)
            ? Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(time)
            : throw CliException.Usage($"{option} '{text}' is not a date or time; use for example 2026-11-30 or 2026-11-30T09:00.");
    }

    private static Argument<string> RunArgument() => new("run") { Description = "The run's ID, or the start of it as 'runs' shows it." };

    private static Option<bool> JsonOption() => new("--json") { Description = "Write JSON to standard output." };

    private static async Task WriteTableAsync(TextWriter output, RepeatedField<RunInfo> runs)
    {
        if (runs.Count > 0)
        {
            var rows = runs.Select(run => new[]
            {
                run.Id[..8],
                LocalTime(run.StartedAt.ToDateTimeOffset()),
                KindName(run.Kind),
                StatusText(run.Status),
                DurationText(run),
                run.RepositoryName,
                SummaryText(run),
            });
            await TextTable.WriteAsync(output, ["ID", "Started", "Kind", "Status", "Duration", "Repository", "Summary"], rows).ConfigureAwait(false);
        }

        await output.WriteLineAsync(runs.Count == 1 ? "1 run" : $"{runs.Count} runs").ConfigureAwait(false);
    }

    /// <summary>
    /// The <c>--json</c> shape of one run:
    /// <c>{ id, kind, status, trigger, ownerSid, repository: { id, name }, plan, sources, startedAt, endedAt, durationMs,
    /// snapshotId, error, warningCount, summary: { files, dirs, bytesRead, bytesAdded, warnings, durationMs } | null,
    /// target | null, restoreSummary: { files, dirs, bytesWritten, filesSkipped, filesFailed, durationMs } | null,
    /// verifySummary: { packs, packsDataRead, problems, durationMs } | null,
    /// pruneSummary: { packsDeleted, packsRepacked, bytesFreed, durationMs } | null, forgetSummary: { kept, removed } | null }</c>
    /// (a restore's <c>sources</c> are the paths it restored; empty for everything),
    /// plus <c>warnings: [ { path, message } ]</c> for <c>runs show</c>. Keep it stable: scripts depend on it.
    /// </summary>
    private static void WriteRun(Utf8JsonWriter writer, RunInfo run, RepeatedField<Contracts.RunWarning>? warnings)
    {
        writer.WriteStartObject();
        writer.WriteString("id", run.Id);
        writer.WriteString("kind", KindName(run.Kind));
        writer.WriteString("status", StatusName(run.Status));
        writer.WriteString("trigger", run.Trigger);
        writer.WriteString("ownerSid", run.OwnerSid);
        writer.WriteStartObject("repository");
        writer.WriteString("id", run.RepositoryId);
        writer.WriteString("name", run.RepositoryName);
        writer.WriteEndObject();
        WriteStringOrNull(writer, "plan", run.PlanName);
        writer.WriteStartArray("sources");
        foreach (var source in run.Sources)
        {
            writer.WriteStringValue(source);
        }

        writer.WriteEndArray();
        writer.WriteString("startedAt", run.StartedAt.ToDateTimeOffset());
        if (run.EndedAt is { } ended)
        {
            writer.WriteString("endedAt", ended.ToDateTimeOffset());
            writer.WriteNumber("durationMs", (long)(ended.ToDateTimeOffset() - run.StartedAt.ToDateTimeOffset()).TotalMilliseconds);
        }
        else
        {
            writer.WriteNull("endedAt");
            writer.WriteNull("durationMs");
        }

        WriteStringOrNull(writer, "snapshotId", run.SnapshotId);
        WriteStringOrNull(writer, "error", run.Error);
        writer.WriteNumber("warningCount", run.WarningCount);
        if (run.Summary is { } summary)
        {
            writer.WriteStartObject("summary");
            writer.WriteNumber("files", summary.Files);
            writer.WriteNumber("dirs", summary.Dirs);
            writer.WriteNumber("bytesRead", summary.BytesRead);
            writer.WriteNumber("bytesAdded", summary.BytesAdded);
            writer.WriteNumber("warnings", summary.Warnings);
            writer.WriteNumber("durationMs", (long)(summary.Duration?.ToTimeSpan() ?? TimeSpan.Zero).TotalMilliseconds);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("summary");
        }

        WriteStringOrNull(writer, "target", run.Target);
        if (run.RestoreSummary is { } restored)
        {
            writer.WriteStartObject("restoreSummary");
            writer.WriteNumber("files", restored.Files);
            writer.WriteNumber("dirs", restored.Dirs);
            writer.WriteNumber("bytesWritten", restored.BytesWritten);
            writer.WriteNumber("filesSkipped", restored.FilesSkipped);
            writer.WriteNumber("filesKeptBoth", restored.FilesKeptBoth);
            writer.WriteNumber("filesFailed", restored.FilesFailed);
            writer.WriteNumber("durationMs", (long)(restored.Duration?.ToTimeSpan() ?? TimeSpan.Zero).TotalMilliseconds);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("restoreSummary");
        }

        if (run.VerifySummary is { } verify)
        {
            writer.WriteStartObject("verifySummary");
            writer.WriteNumber("packs", verify.Packs);
            writer.WriteNumber("packsDataRead", verify.PacksDataRead);
            writer.WriteNumber("problems", verify.Problems);
            writer.WriteNumber("durationMs", (long)(verify.Duration?.ToTimeSpan() ?? TimeSpan.Zero).TotalMilliseconds);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("verifySummary");
        }

        if (run.PruneSummary is { } prune)
        {
            writer.WriteStartObject("pruneSummary");
            writer.WriteNumber("packsDeleted", prune.PacksDeleted);
            writer.WriteNumber("packsRepacked", prune.PacksRepacked);
            writer.WriteNumber("bytesFreed", prune.BytesFreed);
            writer.WriteNumber("durationMs", (long)(prune.Duration?.ToTimeSpan() ?? TimeSpan.Zero).TotalMilliseconds);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("pruneSummary");
        }

        if (run.ForgetSummary is { } forget)
        {
            writer.WriteStartObject("forgetSummary");
            writer.WriteNumber("kept", forget.Kept);
            writer.WriteNumber("removed", forget.Removed);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("forgetSummary");
        }

        if (warnings is not null)
        {
            writer.WriteStartArray("warnings");
            foreach (var warning in warnings)
            {
                writer.WriteStartObject();
                WriteStringOrNull(writer, "path", warning.Path);
                writer.WriteString("message", warning.Message);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    private static void WriteStringOrNull(Utf8JsonWriter writer, string name, string value)
    {
        if (value.Length == 0)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static string LocalTime(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>From start to end, or until now for a run in progress.</summary>
    private static string DurationText(RunInfo run)
    {
        var duration = (run.EndedAt?.ToDateTimeOffset() ?? DateTimeOffset.UtcNow) - run.StartedAt.ToDateTimeOffset();
        return duration.TotalSeconds < 60
            ? $"{duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s"
            : $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}";
    }

    private static string SummaryText(RunInfo run)
    {
        if (run.RestoreSummary is { } restored)
        {
            var restoreWarnings = run.WarningCount == 1 ? "1 warning" : $"{run.WarningCount} warnings";
            return $"{restored.Files} files, {restored.Dirs} folders, wrote {BackupCommand.Bytes(restored.BytesWritten)}, "
                + $"{restored.FilesSkipped} skipped, {restored.FilesKeptBoth} kept both, {restored.FilesFailed} failed, {restoreWarnings}";
        }

        if (run.VerifySummary is { } verify)
        {
            var read = verify.PacksDataRead > 0 ? $", read the data of {verify.PacksDataRead}" : string.Empty;
            var found = verify.Problems switch
            {
                0 => "no problems found",
                1 => "1 problem found",
                _ => $"{verify.Problems} problems found",
            };
            return $"checked {verify.Packs} packs{read}, {found}";
        }

        if (run.PruneSummary is { } prune)
        {
            return $"freed {BackupCommand.Bytes(prune.BytesFreed)}, {prune.PacksDeleted} packs deleted, {prune.PacksRepacked} repacked";
        }

        if (run.ForgetSummary is { } forget)
        {
            return $"{forget.Removed} {(forget.Removed == 1 ? "snapshot" : "snapshots")} removed, {forget.Kept} kept";
        }

        if (run.Summary is not { } summary)
        {
            return run.Error.Length > 0 ? run.Error : "-";
        }

        var warnings = run.WarningCount == 1 ? "1 warning" : $"{run.WarningCount} warnings";
        return $"{summary.Files} files, {summary.Dirs} folders, read {BackupCommand.Bytes(summary.BytesRead)}, added {BackupCommand.Bytes(summary.BytesAdded)}, {warnings}";
    }

    private static string KindName(RunKind kind) => kind switch
    {
        RunKind.Backup => "backup",
        RunKind.Restore => "restore",
        RunKind.Verify => "verify",
        RunKind.Forget => "forget",
        RunKind.Prune => "prune",
        RunKind.ChangePassword => "changePassword",
        RunKind.NewRecoveryKey => "newRecoveryKey",
        _ => "unknown",
    };

    /// <summary>The JSON name of a status (the snapshot JSON's outcome names, plus running and interrupted).</summary>
    private static string StatusName(RunStatus status) => status switch
    {
        RunStatus.Running => "running",
        RunStatus.Succeeded => "succeeded",
        RunStatus.CompletedWithWarnings => "completedWithWarnings",
        RunStatus.Failed => "failed",
        RunStatus.Cancelled => "cancelled",
        RunStatus.Interrupted => "interrupted",
        RunStatus.Skipped => "skipped",
        _ => "unknown",
    };

    private static string StatusText(RunStatus status) => status switch
    {
        RunStatus.CompletedWithWarnings => "Completed with warnings",
        RunStatus.Running => "Running",
        RunStatus.Succeeded => "Succeeded",
        RunStatus.Failed => "Failed",
        RunStatus.Cancelled => "Cancelled",
        RunStatus.Interrupted => "Interrupted",
        RunStatus.Skipped => "Skipped",
        _ => "Unknown",
    };
}
