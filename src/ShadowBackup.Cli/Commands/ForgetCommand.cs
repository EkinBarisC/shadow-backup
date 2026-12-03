using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;

using Microsoft.Extensions.Logging;

using ShadowBackup.Contracts;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>forget</c>: apply a GFS Retention policy per plan or path group and delete the snapshots it drops.</summary>
internal static partial class ForgetCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var defaults = RetentionPolicy.Default;
        var keepLast = Count("--keep-last", "Always keep the newest N snapshots.", defaults.KeepLast);
        var keepHourly = Count("--keep-hourly", "Keep the newest snapshot of each of the last N hours that have one.", defaults.KeepHourly);
        var keepDaily = Count("--keep-daily", "Keep the newest snapshot of each of the last N days that have one.", defaults.KeepDaily);
        var keepWeekly = Count("--keep-weekly", "Keep the newest snapshot of each of the last N weeks (Monday first) that have one.", defaults.KeepWeekly);
        var keepMonthly = Count("--keep-monthly", "Keep the newest snapshot of each of the last N months that have one.", defaults.KeepMonthly);
        var keepYearly = Count("--keep-yearly", "Keep the newest snapshot of each of the last N years that have one.", defaults.KeepYearly);
        var paths = new Option<string[]>("--path")
        {
            Description = "Only consider snapshots whose sources include this path. Repeat to require several.",
            AllowMultipleArgumentsPerToken = false,
        };
        var tags = new Option<string[]>("--tag")
        {
            Description = "Only consider snapshots carrying this tag. Repeat to require several.",
            AllowMultipleArgumentsPerToken = false,
        };
        var plan = new Option<string?>("--plan")
        {
            Description = "Only consider snapshots of this plan (name or ID).",
        };
        var dryRun = new Option<bool>("--dry-run")
        {
            Description = "Show what would be kept and removed without deleting anything.",
        };
        var json = new Option<bool>("--json")
        {
            Description = "Write the decisions as JSON to standard output.",
        };
        var command = new Command(
            "forget",
            "Remove snapshots outside the retention policy, separately for each plan or host-and-paths group. Only snapshot records are deleted; run prune to reclaim space.")
        {
            keepLast, keepHourly, keepDaily, keepWeekly, keepMonthly, keepYearly, paths, tags, plan, dryRun, json,
        };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var parse = context.ParseResult;
            var policy = new RetentionPolicy
            {
                KeepLast = GetCount(parse, keepLast),
                KeepHourly = GetCount(parse, keepHourly),
                KeepDaily = GetCount(parse, keepDaily),
                KeepWeekly = GetCount(parse, keepWeekly),
                KeepMonthly = GetCount(parse, keepMonthly),
                KeepYearly = GetCount(parse, keepYearly),
            };
            try
            {
                policy.Validate();
            }
            catch (ArgumentException ex)
            {
                throw CliException.Usage(ex.Message);
            }

            var filter = new SnapshotFilter { Paths = parse.GetValue(paths) ?? [], Tags = parse.GetValue(tags) ?? [], Plan = parse.GetValue(plan) };
            var request = new ForgetRequest(policy) { Filter = filter, DryRun = parse.GetValue(dryRun) };

            var lockWait = context.LockWaitSeconds;
            var asJson = parse.GetValue(json);
            if (await context.ResolveServiceRepositoryAsync(cancellationToken).ConfigureAwait(false) is { } registered)
            {
                var start = new StartForgetRequest
                {
                    Repository = registered,
                    Policy = ToContract(policy),
                    Plan = filter.Plan ?? string.Empty,
                    DryRun = request.DryRun,
                    LockWaitSeconds = (uint)lockWait,
                };

                // Fully qualified: the service does not share this process's current folder.
                start.Paths.AddRange(filter.Paths.Select(Path.GetFullPath));
                start.Tags.AddRange(filter.Tags);
                var run = await RunFeed.StartAsync(context, client => client.Forget(start, cancellationToken: CancellationToken.None), cancellationToken).ConfigureAwait(false);
                return await WriteServiceResultAsync(context, run, asJson).ConfigureAwait(false);
            }

            using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
            var result = await repository.ForgetAsync(request, cancellationToken).ConfigureAwait(false);
            return await WriteResultAsync(context, result, asJson).ConfigureAwait(false);
        });
        return command;
    }

    /// <summary>Writes how a forget run in the service ended exactly as an in-process forget does, with the same exit code.</summary>
    internal static async Task<ExitCode> WriteServiceResultAsync(CommandContext context, FollowedRun run, bool json)
    {
        if (await RunFeed.WriteWithoutReportAsync(context, run, run.Forget is not null).ConfigureAwait(false) is { } ended)
        {
            return ended;
        }

        var report = run.Forget!;
        var groups = report.Groups.Select(group =>
        {
            var plan = group.PlanId.Length > 0 ? new SnapshotPlan(Guid.Parse(group.PlanId), group.PlanName) : null;
            var host = group.HasHost ? group.Host : null;
            var decisions = group.Decisions.Select(decision => new RetentionDecision(
                new SnapshotInfo(
                    decision.SnapshotId,
                    DateTimeOffset.Parse(decision.Time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    Parent: null,
                    host ?? string.Empty,
                    plan,
                    [.. group.Paths],
                    Tags: [],
                    RunOutcome.Succeeded,
                    new BackupSummary(0, 0, 0, 0, 0, TimeSpan.Zero)),
                (KeepReasons)decision.KeepReasons));
            return new RetentionGroup(plan, host, [.. group.Paths], [.. decisions]);
        });
        var result = new ForgetResult(RunFeed.OutcomeOf(run.Run.Status), [.. groups], report.DryRun, run.Warnings)
        {
            Error = report.Error.Length > 0 ? report.Error : null,
        };
        return await WriteResultAsync(context, result, json).ConfigureAwait(false);
    }

    /// <summary>Writes what forget decided and returns its exit code. In-process and service runs write exactly the same.</summary>
    private static async Task<ExitCode> WriteResultAsync(CommandContext context, ForgetResult result, bool json)
    {
        LogForgot(context.Logger, result.Outcome, result.Kept, result.Removed, result.DryRun);
        await context.WriteWarningsAsync(result.Warnings).ConfigureAwait(false);
        if (result.Outcome is RunOutcome.Cancelled or RunOutcome.Failed)
        {
            return await context.ExitCodeForAsync(
                result.Outcome,
                $"Forget failed; some snapshots the policy removes may remain, run it again: {result.Error}").ConfigureAwait(false);
        }

        if (json)
        {
            await context.Host.Output.WriteLineAsync(ToJson(result)).ConfigureAwait(false);
        }
        else
        {
            await WriteTextAsync(context.Host.Output, result).ConfigureAwait(false);
        }

        return result.Outcome == RunOutcome.CompletedWithWarnings ? ExitCode.CompletedWithWarnings : ExitCode.Success;
    }

    private static Contracts.RetentionPolicy ToContract(RetentionPolicy policy)
    {
        var contract = new Contracts.RetentionPolicy();
        if (policy.KeepLast is { } last)
        {
            contract.KeepLast = (uint)last;
        }

        if (policy.KeepHourly is { } hourly)
        {
            contract.KeepHourly = (uint)hourly;
        }

        if (policy.KeepDaily is { } daily)
        {
            contract.KeepDaily = (uint)daily;
        }

        if (policy.KeepWeekly is { } weekly)
        {
            contract.KeepWeekly = (uint)weekly;
        }

        if (policy.KeepMonthly is { } monthly)
        {
            contract.KeepMonthly = (uint)monthly;
        }

        if (policy.KeepYearly is { } yearly)
        {
            contract.KeepYearly = (uint)yearly;
        }

        return contract;
    }

    /// <summary>
    /// A retention count: a non-negative integer or <c>unlimited</c>, parsed to <see cref="Unlimited"/> because
    /// System.CommandLine cannot return null from a custom parser of a value type.
    /// </summary>
    private static Option<int> Count(string name, string description, int? defaultValue) => new(name)
    {
        Description = $"{description} A number or 'unlimited'. Default: {Display(defaultValue)}.",
        HelpName = "n",
        DefaultValueFactory = _ => defaultValue ?? Unlimited,
        CustomParser = ParseCount,
    };

    private const int Unlimited = -1;

    private static int? GetCount(ParseResult parse, Option<int> option) => parse.GetValue(option) is var count and not Unlimited ? count : null;

    private static int ParseCount(ArgumentResult result)
    {
        var token = result.Tokens.Count == 1 ? result.Tokens[0].Value : string.Empty;
        if (string.Equals(token, "unlimited", StringComparison.OrdinalIgnoreCase))
        {
            return Unlimited;
        }

        if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            return count;
        }

        result.AddError($"'{token}' is not a valid count for {result.Parent?.ToString() ?? "the option"}: use a number of 0 or more, or 'unlimited'.");
        return 0;
    }

    private static string Display(int? count) => count?.ToString(CultureInfo.InvariantCulture) ?? "unlimited";

    private static async Task WriteTextAsync(TextWriter output, ForgetResult result)
    {
        foreach (var group in result.Groups)
        {
            var title = group.Plan is { } plan
                ? $"Plan {plan.Name} ({plan.Id})"
                : $"Host {group.Host}: {string.Join(", ", group.Paths)}";
            await output.WriteLineAsync(title).ConfigureAwait(false);
            var rows = group.Decisions.Select(decision => new[]
            {
                decision.Keep ? "keep" : "remove",
                decision.Snapshot.Id[..8],
                decision.Snapshot.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                decision.Keep ? string.Join(", ", ReasonNames(decision.Reasons)) : "-",
            });
            await TextTable.WriteAsync(output, header: null, rows).ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
        }

        var kept = result.Kept == 1 ? "1 snapshot" : $"{result.Kept} snapshots";
        await output.WriteLineAsync(result.DryRun
            ? $"Dry run: {kept} would be kept, {result.Removed} removed."
            : $"{kept} kept, {result.Removed} removed.").ConfigureAwait(false);
    }

    private static IEnumerable<string> ReasonNames(KeepReasons reasons) =>
        Enum.GetValues<KeepReasons>()
            .Where(reason => reason != KeepReasons.None && reasons.HasFlag(reason))
            .Select(reason => reason.ToString().ToLowerInvariant());

    /// <summary>
    /// The <c>--json</c> shape: <c>{ dryRun, kept, removed, groups: [ { plan: { id, name } | null, host: string | null,
    /// paths: [...], snapshots: [ { id, time, keep, reasons: ["last" | "hourly" | "daily" | "weekly" | "monthly" | "yearly"] } ] } ] }</c>.
    /// Groups are in the order of their oldest snapshot; snapshots oldest first. Keep it stable: scripts depend on it.
    /// </summary>
    private static string ToJson(ForgetResult result) => CliJson.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteBoolean("dryRun", result.DryRun);
        writer.WriteNumber("kept", result.Kept);
        writer.WriteNumber("removed", result.Removed);
        writer.WriteStartArray("groups");
        foreach (var group in result.Groups)
        {
            writer.WriteStartObject();
            if (group.Plan is { } plan)
            {
                writer.WriteStartObject("plan");
                writer.WriteString("id", plan.Id);
                writer.WriteString("name", plan.Name);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("plan");
            }

            writer.WriteString("host", group.Host);
            writer.WriteStartArray("paths");
            foreach (var path in group.Paths)
            {
                writer.WriteStringValue(path);
            }

            writer.WriteEndArray();
            writer.WriteStartArray("snapshots");
            foreach (var decision in group.Decisions)
            {
                writer.WriteStartObject();
                writer.WriteString("id", decision.Snapshot.Id);
                writer.WriteString("time", decision.Snapshot.Time);
                writer.WriteBoolean("keep", decision.Keep);
                writer.WriteStartArray("reasons");
                foreach (var reason in ReasonNames(decision.Reasons))
                {
                    writer.WriteStringValue(reason);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    });

    [LoggerMessage(Level = LogLevel.Information, Message = "Forget ended {Outcome}: kept {Kept} and removed {Removed} snapshots (dry run: {DryRun})")]
    private static partial void LogForgot(ILogger logger, RunOutcome outcome, int kept, int removed, bool dryRun);
}
