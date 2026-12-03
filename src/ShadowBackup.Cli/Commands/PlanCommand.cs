using System.CommandLine;
using System.Globalization;
using System.Text.Json;

using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;

using ShadowBackup.Contracts;

using ContractRetention = ShadowBackup.Contracts.RetentionPolicy;

namespace ShadowBackup.Cli.Commands;

/// <summary>
/// <c>plan create</c>, <c>list</c>, <c>show</c>, <c>edit</c>, <c>pause</c>, <c>resume</c>, <c>delete</c> and
/// <c>run</c>: Plans saved in the service. A plan is addressed by its name, its ID or the start of its ID. A standard
/// user sees and manages only their own plans.
/// </summary>
internal static class PlanCommand
{
    private static readonly string[] DayNames = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    public static Command Create(CliHost host, GlobalOptions globals) =>
        new("plan", "Manage backup plans saved in the Shadow Backup service.")
        {
            CreatePlan(host, globals),
            List(host, globals),
            Show(host, globals),
            Edit(host, globals),
            Pause(host, globals),
            Resume(host, globals),
            Delete(host, globals),
            Run(host, globals),
        };

    private static Command CreatePlan(CliHost host, GlobalOptions globals)
    {
        var name = new Argument<string>("name") { Description = "The plan's name, unique among your plans." };
        var sources = new Argument<string[]>("sources")
        {
            Description = "Folders or files to back up. Each becomes a top-level entry of the plan's snapshots.",
            Arity = ArgumentArity.OneOrMore,
        };
        var options = new DefinitionOptions();
        var command = new Command(
            "create",
            "Save a new plan backing up into a registered repository (--repo). It gets the default retention (24 hourly, 30 daily, 12 weekly, 60 monthly, all yearly) unless --keep-* says otherwise.")
        {
            name, sources,
        };
        options.AddTo(command, forEdit: false);
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var definition = new PlanDefinition
            {
                Name = context.ParseResult.GetValue(name)!,
                Repository = RegisteredRepository(context),
                IncludeCloudOnlyFiles = context.ParseResult.GetValue(options.IncludeCloudOnlyFiles) ?? false,
                Conditions = new PlanConditions
                {
                    NotOnBattery = context.ParseResult.GetValue(options.NotOnBattery) ?? false,
                    NotOnMeteredConnection = context.ParseResult.GetValue(options.NotOnMeteredConnection) ?? false,
                },
            };
            options.ApplyIdle(context.ParseResult, definition.Conditions);
            definition.Sources.AddRange((context.ParseResult.GetValue(sources) ?? []).Select(Path.GetFullPath));
            definition.Excludes.AddRange(context.ParseResult.GetValue(options.Excludes) ?? []);
            definition.Triggers.AddRange(options.Triggers(context.ParseResult) ?? []);
            if (options.HasRetention(context.ParseResult))
            {
                definition.Retention = options.Retention(context.ParseResult, DefaultRetention());
            }

            using var channel = context.CreateServiceChannel();
            var reply = await new Plans.PlansClient(channel).CreateAsync(new CreatePlanRequest { Definition = definition }, cancellationToken: cancellationToken).ConfigureAwait(false);

            await context.Host.Output.WriteLineAsync($"Created plan {reply.Plan.Definition.Name} ({reply.Plan.Id[..8]}).").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static Command List(CliHost host, GlobalOptions globals)
    {
        var json = JsonOption();
        var command = new Command("list", "List your plans (every plan for an administrator).") { json };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new Plans.PlansClient(channel).ListAsync(new ListPlansRequest(), cancellationToken: cancellationToken).ConfigureAwait(false);

            if (context.ParseResult.GetValue(json))
            {
                await context.Host.Output.WriteLineAsync(CliJson.Write(writer =>
                {
                    writer.WriteStartArray();
                    foreach (var plan in reply.Plans)
                    {
                        WritePlan(writer, plan);
                    }

                    writer.WriteEndArray();
                })).ConfigureAwait(false);
                return ExitCode.Success;
            }

            var output = context.Host.Output;
            if (reply.Plans.Count > 0)
            {
                var rows = reply.Plans.Select(plan => new[]
                {
                    plan.Definition.Name,
                    plan.Id[..8],
                    RepositoryText(plan),
                    plan.Paused ? "paused" : "active",
                    NextRunText(plan, brief: true),
                    LastSuccessText(plan),
                    string.Join(", ", plan.Definition.Sources),
                });
                await TextTable.WriteAsync(output, ["Name", "ID", "Repository", "Status", "Next run", "Last success", "Sources"], rows).ConfigureAwait(false);
            }

            await output.WriteLineAsync(reply.Plans.Count == 1 ? "1 plan" : $"{reply.Plans.Count} plans").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static Command Show(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var json = JsonOption();
        var command = new Command("show", "Show one plan: sources, excludes, repository, triggers, conditions and retention.") { plan, json };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var info = (await new Plans.PlansClient(channel).GetAsync(
                new GetPlanRequest { Plan = context.ParseResult.GetValue(plan)! }, cancellationToken: cancellationToken).ConfigureAwait(false)).Plan;

            var output = context.Host.Output;
            if (context.ParseResult.GetValue(json))
            {
                await output.WriteLineAsync(CliJson.Write(writer => WritePlan(writer, info))).ConfigureAwait(false);
                return ExitCode.Success;
            }

            var definition = info.Definition;
            await output.WriteLineAsync($"Plan:        {definition.Name}").ConfigureAwait(false);
            await output.WriteLineAsync($"ID:          {info.Id}").ConfigureAwait(false);
            await output.WriteLineAsync($"Owner:       {info.OwnerSid}").ConfigureAwait(false);
            await output.WriteLineAsync($"Status:      {(info.Paused ? "paused" : "active")}").ConfigureAwait(false);
            await output.WriteLineAsync($"Next run:    {NextRunText(info, brief: false)}").ConfigureAwait(false);
            await output.WriteLineAsync($"Last run:    {LastRunText(info)}").ConfigureAwait(false);
            await output.WriteLineAsync($"Last success: {LastSuccessText(info)}").ConfigureAwait(false);
            await output.WriteLineAsync($"Repository:  {RepositoryText(info)}").ConfigureAwait(false);
            await output.WriteLineAsync($"Sources:     {string.Join(", ", definition.Sources)}").ConfigureAwait(false);
            await output.WriteLineAsync($"Excludes:    {(definition.Excludes.Count == 0 ? "-" : string.Join(", ", definition.Excludes))}").ConfigureAwait(false);
            await output.WriteLineAsync($"Triggers:    {(definition.Triggers.Count == 0 ? "manual only" : string.Join("; ", definition.Triggers.Select(TriggerText)))}").ConfigureAwait(false);
            await output.WriteLineAsync($"Conditions:  {ConditionsText(definition.Conditions)}").ConfigureAwait(false);
            await output.WriteLineAsync($"Retention:   {RetentionText(definition.Retention)}").ConfigureAwait(false);
            await output.WriteLineAsync($"Cloud files: {(definition.IncludeCloudOnlyFiles ? "backed up (downloaded)" : "skipped unless stored on this PC")}").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static Command Edit(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var name = new Option<string?>("--name") { Description = "Rename the plan. Its snapshots keep the old name; the plan ID stays." };
        var addSources = new Option<string[]>("--add-source") { Description = "Add a folder or file to back up. Repeat for several.", AllowMultipleArgumentsPerToken = false };
        var removeSources = new Option<string[]>("--remove-source") { Description = "Stop backing up a source. Repeat for several.", AllowMultipleArgumentsPerToken = false };
        var removeExcludes = new Option<string[]>("--remove-exclude") { Description = "Remove an exclude pattern. Repeat for several.", AllowMultipleArgumentsPerToken = false };
        var noTriggers = new Option<bool>("--no-triggers") { Description = "Remove every trigger: the plan then runs only with 'plan run'." };
        var defaultRetention = new Option<bool>("--default-retention") { Description = "Go back to the default retention policy." };
        var options = new DefinitionOptions();
        var command = new Command(
            "edit",
            "Change a plan. --repo moves it to another registered repository; trigger options replace all its triggers; --keep-* change those retention counts; --exclude adds excludes.")
        {
            plan, name, addSources, removeSources, removeExcludes, noTriggers, defaultRetention,
        };
        options.AddTo(command, forEdit: true);
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var parse = context.ParseResult;
            using var channel = context.CreateServiceChannel();
            var client = new Plans.PlansClient(channel);
            var info = (await client.GetAsync(new GetPlanRequest { Plan = parse.GetValue(plan)! }, cancellationToken: cancellationToken).ConfigureAwait(false)).Plan;

            var definition = info.Definition.Clone();
            definition.Repository = info.RepositoryId;
            if (parse.GetValue(name) is { } newName)
            {
                definition.Name = newName;
            }

            if (context.ExplicitRepository is { } repository)
            {
                definition.Repository = context.ResolveRegisteredRepository()
                    ?? throw CliException.Usage($"--repo must name a repository registered with the service, not a folder ('{repository}'). Register it with 'repo add' first.");
            }

            var removed = (parse.GetValue(removeSources) ?? []).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sources = definition.Sources.Where(source => !removed.Contains(source)).Concat((parse.GetValue(addSources) ?? []).Select(Path.GetFullPath)).ToList();
            definition.Sources.Clear();
            definition.Sources.AddRange(sources);

            var droppedExcludes = (parse.GetValue(removeExcludes) ?? []).ToHashSet(StringComparer.Ordinal);
            var excludes = definition.Excludes.Where(exclude => !droppedExcludes.Contains(exclude)).Concat(parse.GetValue(options.Excludes) ?? []).ToList();
            definition.Excludes.Clear();
            definition.Excludes.AddRange(excludes);

            if (parse.GetValue(noTriggers))
            {
                definition.Triggers.Clear();
            }

            if (options.Triggers(parse) is { } triggers)
            {
                definition.Triggers.Clear();
                definition.Triggers.AddRange(triggers);
            }

            definition.Conditions ??= new PlanConditions();
            definition.Conditions.NotOnBattery = parse.GetValue(options.NotOnBattery) ?? definition.Conditions.NotOnBattery;
            definition.Conditions.NotOnMeteredConnection = parse.GetValue(options.NotOnMeteredConnection) ?? definition.Conditions.NotOnMeteredConnection;
            options.ApplyIdle(parse, definition.Conditions);
            definition.IncludeCloudOnlyFiles = parse.GetValue(options.IncludeCloudOnlyFiles) ?? definition.IncludeCloudOnlyFiles;

            var baseRetention = parse.GetValue(defaultRetention) ? DefaultRetention() : definition.Retention ?? DefaultRetention();
            definition.Retention = options.Retention(parse, baseRetention);

            var reply = await client.UpdateAsync(new UpdatePlanRequest { Plan = info.Id, Definition = definition }, cancellationToken: cancellationToken).ConfigureAwait(false);
            await context.Host.Output.WriteLineAsync($"Saved plan {reply.Plan.Definition.Name} ({reply.Plan.Id[..8]}).").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static Command Pause(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var command = new Command("pause", "Stop a plan's triggers from starting runs. 'plan run' still works.") { plan };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new Plans.PlansClient(channel).PauseAsync(
                new PausePlanRequest { Plan = context.ParseResult.GetValue(plan)! }, cancellationToken: cancellationToken).ConfigureAwait(false);
            await context.Host.Output.WriteLineAsync($"Paused plan {reply.Plan.Definition.Name}: its triggers start no runs until 'plan resume'.").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static Command Resume(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var command = new Command("resume", "Let a paused plan's triggers start runs again.") { plan };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new Plans.PlansClient(channel).ResumeAsync(
                new ResumePlanRequest { Plan = context.ParseResult.GetValue(plan)! }, cancellationToken: cancellationToken).ConfigureAwait(false);
            await context.Host.Output.WriteLineAsync($"Resumed plan {reply.Plan.Definition.Name}.").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static Command Delete(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var command = new Command("delete", "Delete a plan. Its snapshots stay in the repository; 'forget' removes snapshots.") { plan };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var reply = await new Plans.PlansClient(channel).DeleteAsync(
                new DeletePlanRequest { Plan = context.ParseResult.GetValue(plan)! }, cancellationToken: cancellationToken).ConfigureAwait(false);
            await context.Host.Output.WriteLineAsync(
                $"Deleted plan {reply.Plan.Definition.Name}. Its snapshots are still in repository {RepositoryText(reply.Plan)}.").ConfigureAwait(false);
            return ExitCode.Success;
        });
        return command;
    }

    private static Command Run(CliHost host, GlobalOptions globals)
    {
        var plan = PlanArgument();
        var command = new Command(
            "run",
            "Back up a plan now and follow the run to the end, as 'backup' does. Ctrl+C cancels the run.")
        {
            plan,
        };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var channel = context.CreateServiceChannel();
            var request = new RunPlanRequest { Plan = context.ParseResult.GetValue(plan)!, LockWaitSeconds = (uint)context.LockWaitSeconds };

            // The call is not tied to Ctrl+C: the feed is read until the service says how the (cancelled) run ended.
            using var call = new Plans.PlansClient(channel).Run(request, cancellationToken: CancellationToken.None);
            var run = await RunFeed.FollowAsync(context, new Contracts.Runs.RunsClient(channel), call.ResponseStream, cancelRunOnInterrupt: true, cancellationToken).ConfigureAwait(false);
            return await RunFeed.WriteBackupResultAsync(context, run).ConfigureAwait(false);
        });
        return command;
    }

    /// <summary>The registered repository <c>--repo</c> (else the environment) names; a folder is refused.</summary>
    private static string RegisteredRepository(CommandContext context) =>
        context.ResolveRegisteredRepository()
        ?? throw CliException.Usage($"--repo must name a repository registered with the service, not a folder ('{context.ResolveRepositoryPath()}'). Register it with 'repo add' first.");

    private static Argument<string> PlanArgument() => new("plan") { Description = "The plan's name or ID (or the start of its ID, as 'plan list' shows it)." };

    private static Option<bool> JsonOption() => new("--json") { Description = "Write JSON to standard output." };

    private static ContractRetention DefaultRetention() => new() { KeepLast = 0, KeepHourly = 24, KeepDaily = 30, KeepWeekly = 12, KeepMonthly = 60 };

    private static string RepositoryText(PlanInfo plan) =>
        plan.RepositoryName.Length > 0 ? plan.RepositoryName : $"{plan.RepositoryId} (no longer registered)";

    /// <summary>
    /// The <c>--json</c> shape of one plan:
    /// <c>{ id, name, ownerSid, repository: { id, name | null }, sources, excludes, triggers: [ { kind: "interval",
    /// everyMinutes } | { kind: "daily", time: "HH:mm" } | { kind: "weekly", days: ["monday", ...], time } |
    /// { kind: "driveConnect" } ], conditions: { notOnBattery, notOnMeteredConnection, waitForIdle,
    /// idleMinutes, idleMaxWaitMinutes }, retention: { keepLast,
    /// keepHourly, keepDaily, keepWeekly, keepMonthly, keepYearly } (null = unlimited), includeCloudOnlyFiles, paused,
    /// createdAt, nextRunAt (null = none), waitingForConditions, waitingReason ("battery" | "idle" | "driveNotConnected" |
    /// null), lastSucceededAt (null = never), lastRun ({ id, status, startedAt, endedAt, error } | null) }</c>. Keep it
    /// stable: scripts depend on it.
    /// </summary>
    private static void WritePlan(Utf8JsonWriter writer, PlanInfo plan)
    {
        var definition = plan.Definition;
        writer.WriteStartObject();
        writer.WriteString("id", plan.Id);
        writer.WriteString("name", definition.Name);
        writer.WriteString("ownerSid", plan.OwnerSid);
        writer.WriteStartObject("repository");
        writer.WriteString("id", plan.RepositoryId);
        if (plan.RepositoryName.Length > 0)
        {
            writer.WriteString("name", plan.RepositoryName);
        }
        else
        {
            writer.WriteNull("name");
        }

        writer.WriteEndObject();
        WriteStrings(writer, "sources", definition.Sources);
        WriteStrings(writer, "excludes", definition.Excludes);
        writer.WriteStartArray("triggers");
        foreach (var trigger in definition.Triggers)
        {
            writer.WriteStartObject();
            switch (trigger.KindCase)
            {
                case PlanTrigger.KindOneofCase.Interval:
                    writer.WriteString("kind", "interval");
                    writer.WriteNumber("everyMinutes", (long)(trigger.Interval.Every?.ToTimeSpan() ?? TimeSpan.Zero).TotalMinutes);
                    break;
                case PlanTrigger.KindOneofCase.Daily:
                    writer.WriteString("kind", "daily");
                    writer.WriteString("time", TimeText(trigger.Daily.MinuteOfDay));
                    break;
                case PlanTrigger.KindOneofCase.Weekly:
                    writer.WriteString("kind", "weekly");
                    writer.WriteStartArray("days");
                    foreach (var day in trigger.Weekly.Days)
                    {
                        writer.WriteStringValue(DayName(day));
                    }

                    writer.WriteEndArray();
                    writer.WriteString("time", TimeText(trigger.Weekly.MinuteOfDay));
                    break;
                default:
                    writer.WriteString("kind", "driveConnect");
                    break;
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartObject("conditions");
        writer.WriteBoolean("notOnBattery", definition.Conditions?.NotOnBattery ?? false);
        writer.WriteBoolean("notOnMeteredConnection", definition.Conditions?.NotOnMeteredConnection ?? false);
        writer.WriteBoolean("waitForIdle", definition.Conditions?.WaitForIdle ?? false);
        writer.WriteNumber("idleMinutes", definition.Conditions?.IdleMinutes ?? 0);
        writer.WriteNumber("idleMaxWaitMinutes", definition.Conditions?.IdleMaxWaitMinutes ?? 0);
        writer.WriteEndObject();
        var retention = definition.Retention ?? new ContractRetention();
        writer.WriteStartObject("retention");
        WriteCount(writer, "keepLast", retention.HasKeepLast, retention.KeepLast);
        WriteCount(writer, "keepHourly", retention.HasKeepHourly, retention.KeepHourly);
        WriteCount(writer, "keepDaily", retention.HasKeepDaily, retention.KeepDaily);
        WriteCount(writer, "keepWeekly", retention.HasKeepWeekly, retention.KeepWeekly);
        WriteCount(writer, "keepMonthly", retention.HasKeepMonthly, retention.KeepMonthly);
        WriteCount(writer, "keepYearly", retention.HasKeepYearly, retention.KeepYearly);
        writer.WriteEndObject();
        writer.WriteBoolean("includeCloudOnlyFiles", definition.IncludeCloudOnlyFiles);
        writer.WriteBoolean("paused", plan.Paused);
        writer.WriteString("createdAt", plan.CreatedAt.ToDateTimeOffset());
        if (plan.NextRunAt is { } next)
        {
            writer.WriteString("nextRunAt", next.ToDateTimeOffset());
        }
        else
        {
            writer.WriteNull("nextRunAt");
        }

        writer.WriteBoolean("waitingForConditions", plan.WaitingForConditions);
        if (WaitingReasonName(plan.WaitingReason) is { } reason)
        {
            writer.WriteString("waitingReason", reason);
        }
        else
        {
            writer.WriteNull("waitingReason");
        }

        if (plan.LastSucceededAt is { } succeeded)
        {
            writer.WriteString("lastSucceededAt", succeeded.ToDateTimeOffset());
        }
        else
        {
            writer.WriteNull("lastSucceededAt");
        }

        if (plan.LastRun is { } run)
        {
            writer.WriteStartObject("lastRun");
            writer.WriteString("id", run.Id);
            writer.WriteString("status", RunStatusName(run.Status));
            writer.WriteString("startedAt", run.StartedAt.ToDateTimeOffset());
            if (run.EndedAt is { } ended)
            {
                writer.WriteString("endedAt", ended.ToDateTimeOffset());
            }
            else
            {
                writer.WriteNull("endedAt");
            }

            writer.WriteString("error", run.Error);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("lastRun");
        }

        writer.WriteEndObject();
    }

    private static string? WaitingReasonName(PlanWaitingReason reason) => reason switch
    {
        PlanWaitingReason.Battery => "battery",
        PlanWaitingReason.Idle => "idle",
        PlanWaitingReason.DriveNotConnected => "driveNotConnected",
        _ => null,
    };

    private static string RunStatusName(RunStatus status) => status switch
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

    /// <summary>When the plan's last backup that stored a snapshot ended, in local time; "never" before its first.</summary>
    private static string LastSuccessText(PlanInfo plan) =>
        plan.LastSucceededAt is { } succeeded ? LocalTime(succeeded) : "never";

    /// <summary>When the plan's last backup started and how it ended (with its error); "-" before its first.</summary>
    private static string LastRunText(PlanInfo plan)
    {
        if (plan.LastRun is not { } run)
        {
            return "-";
        }

        var status = run.Status switch
        {
            RunStatus.CompletedWithWarnings => $"completed with {run.WarningCount} warning(s)",
            _ => RunStatusName(run.Status),
        };
        return run.Error.Length > 0 ? $"{LocalTime(run.StartedAt)}, {status}: {run.Error}" : $"{LocalTime(run.StartedAt)}, {status}";
    }

    private static string LocalTime(Google.Protobuf.WellKnownTypes.Timestamp time) =>
        time.ToDateTimeOffset().ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// When the plan's triggers next start a run, in local time; "-" when they never do (paused, or no time trigger).
    /// A run held back by a condition says what it waits for.
    /// </summary>
    private static string NextRunText(PlanInfo plan, bool brief)
    {
        if (plan.WaitingForConditions)
        {
            if (brief)
            {
                return "waiting";
            }

            return plan.WaitingReason switch
            {
                PlanWaitingReason.Battery => "waiting for its conditions (AC power)",
                PlanWaitingReason.Idle => "waiting for its conditions (the PC to be idle)",
                PlanWaitingReason.DriveNotConnected => "waiting for its repository's disk to be connected",
                _ => "waiting for its conditions",
            };
        }

        return plan.NextRunAt is { } next ? LocalTime(next) : "-";
    }

    private static void WriteStrings(Utf8JsonWriter writer, string name, RepeatedField<string> values)
    {
        writer.WriteStartArray(name);
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    private static void WriteCount(Utf8JsonWriter writer, string name, bool has, uint count)
    {
        if (has)
        {
            writer.WriteNumber(name, count);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static string TriggerText(PlanTrigger trigger) => trigger.KindCase switch
    {
        PlanTrigger.KindOneofCase.Interval => $"every {IntervalText(trigger.Interval.Every?.ToTimeSpan() ?? TimeSpan.Zero)}",
        PlanTrigger.KindOneofCase.Daily => $"daily at {TimeText(trigger.Daily.MinuteOfDay)}",
        PlanTrigger.KindOneofCase.Weekly =>
            $"weekly on {string.Join(",", trigger.Weekly.Days.Select(day => DayNames[(int)day - 1]))} at {TimeText(trigger.Weekly.MinuteOfDay)}",
        _ => "when the destination drive is connected",
    };

    private static string IntervalText(TimeSpan every) =>
        every.TotalMinutes % 60 == 0 ? $"{(long)every.TotalHours}h" : $"{(long)every.TotalMinutes}m";

    private static string ConditionsText(PlanConditions? conditions)
    {
        var parts = new List<string>();
        if (conditions?.NotOnBattery == true)
        {
            parts.Add("not on battery");
        }

        if (conditions?.NotOnMeteredConnection == true)
        {
            parts.Add("not on a metered connection");
        }

        if (conditions?.WaitForIdle == true)
        {
            parts.Add($"when idle for {IntervalText(TimeSpan.FromMinutes(conditions.IdleMinutes))} (waits at most {IntervalText(TimeSpan.FromMinutes(conditions.IdleMaxWaitMinutes))})");
        }

        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    private static string RetentionText(ContractRetention? retention)
    {
        retention ??= new ContractRetention();
        static string Count(bool has, uint count) => has ? count.ToString(CultureInfo.InvariantCulture) : "all";
        return $"last {Count(retention.HasKeepLast, retention.KeepLast)}, hourly {Count(retention.HasKeepHourly, retention.KeepHourly)}, " +
            $"daily {Count(retention.HasKeepDaily, retention.KeepDaily)}, weekly {Count(retention.HasKeepWeekly, retention.KeepWeekly)}, " +
            $"monthly {Count(retention.HasKeepMonthly, retention.KeepMonthly)}, yearly {Count(retention.HasKeepYearly, retention.KeepYearly)}";
    }

    private static string TimeText(uint minuteOfDay) => $"{minuteOfDay / 60:00}:{minuteOfDay % 60:00}";

    private static string DayName(Weekday day) => day switch
    {
        Weekday.Monday => "monday",
        Weekday.Tuesday => "tuesday",
        Weekday.Wednesday => "wednesday",
        Weekday.Thursday => "thursday",
        Weekday.Friday => "friday",
        Weekday.Saturday => "saturday",
        Weekday.Sunday => "sunday",
        _ => "unknown",
    };

    /// <summary>The definition options <c>plan create</c> and <c>plan edit</c> share.</summary>
    private sealed class DefinitionOptions
    {
        public Option<string[]> Excludes { get; } = new("--exclude", "-e")
        {
            Description = "A path pattern never to back up, e.g. '**/node_modules' or '*.tmp'. Repeat for several.",
            AllowMultipleArgumentsPerToken = false,
        };

        public Option<string[]> Every { get; } = new("--every")
        {
            Description = "Run every N minutes or hours: '30m', '2h'. Repeat for several.",
            AllowMultipleArgumentsPerToken = false,
        };

        public Option<string[]> Daily { get; } = new("--daily")
        {
            Description = "Run every day at a local time: '21:30'. Repeat for several.",
            AllowMultipleArgumentsPerToken = false,
        };

        public Option<string[]> Weekly { get; } = new("--weekly")
        {
            Description = "Run on some days at a local time: 'mon,thu@08:15' (mon tue wed thu fri sat sun). Repeat for several.",
            AllowMultipleArgumentsPerToken = false,
        };

        public Option<bool> OnDriveConnect { get; } = new("--on-drive-connect")
        {
            Description = "Run when the repository's destination drive is connected.",
        };

        public Option<bool?> NotOnBattery { get; } = new("--not-on-battery")
        {
            Description = "Scheduled runs wait while the PC is on battery.",
        };

        public Option<bool?> NotOnMeteredConnection { get; } = new("--not-on-metered-connection")
        {
            Description = "Scheduled runs into a cloud destination wait on a metered connection.",
        };

        public Option<bool?> WaitForIdle { get; } = new("--wait-for-idle")
        {
            Description = "Scheduled runs wait until you have not used the keyboard or mouse for a while (--idle-for) in any of your sessions; needs the tray app.",
        };

        public Option<string?> IdleFor { get; } = new("--idle-for")
        {
            Description = "How long you must be idle for --wait-for-idle: '10m' (the default), '1h'.",
        };

        public Option<string?> IdleMaxWait { get; } = new("--idle-max-wait")
        {
            Description = "How long a run waits for idle at most before it starts anyway: '4h' (the default), '90m'.",
        };

        public Option<bool?> IncludeCloudOnlyFiles { get; } = new("--include-cloud-only-files")
        {
            Description = "Also back up cloud files that are not stored on this PC (OneDrive, Dropbox...), which downloads them.",
        };

        public Option<string?> KeepLast { get; } = Keep("--keep-last", "The newest N snapshots are always kept");

        public Option<string?> KeepHourly { get; } = Keep("--keep-hourly", "Hours with a snapshot to keep one of");

        public Option<string?> KeepDaily { get; } = Keep("--keep-daily", "Days with a snapshot to keep one of");

        public Option<string?> KeepWeekly { get; } = Keep("--keep-weekly", "Weeks with a snapshot to keep one of");

        public Option<string?> KeepMonthly { get; } = Keep("--keep-monthly", "Months with a snapshot to keep one of");

        public Option<string?> KeepYearly { get; } = Keep("--keep-yearly", "Years with a snapshot to keep one of");

        private IEnumerable<Option<string?>> KeepOptions => [KeepLast, KeepHourly, KeepDaily, KeepWeekly, KeepMonthly, KeepYearly];

        public void AddTo(Command command, bool forEdit)
        {
            if (forEdit)
            {
                Excludes.Description = "Add an exclude pattern, e.g. '**/node_modules'. Repeat for several.";
                NotOnBattery.Description += " 'false' turns it off.";
                NotOnMeteredConnection.Description += " 'false' turns it off.";
                WaitForIdle.Description += " 'false' turns it off.";
                IncludeCloudOnlyFiles.Description += " 'false' turns it off.";
            }

            command.Options.Add(Excludes);
            command.Options.Add(Every);
            command.Options.Add(Daily);
            command.Options.Add(Weekly);
            command.Options.Add(OnDriveConnect);
            command.Options.Add(NotOnBattery);
            command.Options.Add(NotOnMeteredConnection);
            command.Options.Add(WaitForIdle);
            command.Options.Add(IdleFor);
            command.Options.Add(IdleMaxWait);
            command.Options.Add(IncludeCloudOnlyFiles);
            foreach (var keep in KeepOptions)
            {
                command.Options.Add(keep);
            }
        }

        /// <summary>Sets the wait-for-idle condition from the options given, keeping what <paramref name="conditions"/> has for the others.</summary>
        public void ApplyIdle(ParseResult parse, PlanConditions conditions)
        {
            conditions.WaitForIdle = parse.GetValue(WaitForIdle) ?? conditions.WaitForIdle;
            if (parse.GetValue(IdleFor) is { } idleFor)
            {
                conditions.IdleMinutes = (uint)ParseInterval(idleFor, "--idle-for").TotalMinutes;
            }

            if (parse.GetValue(IdleMaxWait) is { } maxWait)
            {
                conditions.IdleMaxWaitMinutes = (uint)ParseInterval(maxWait, "--idle-max-wait").TotalMinutes;
            }
        }

        /// <summary>The triggers given, in order; <see langword="null"/> when no trigger option was given.</summary>
        public List<PlanTrigger>? Triggers(ParseResult parse)
        {
            var triggers = new List<PlanTrigger>();
            triggers.AddRange((parse.GetValue(Every) ?? []).Select(every => new PlanTrigger
            {
                Interval = new IntervalTrigger { Every = Duration.FromTimeSpan(ParseInterval(every)) },
            }));
            triggers.AddRange((parse.GetValue(Daily) ?? []).Select(time => new PlanTrigger { Daily = new DailyTrigger { MinuteOfDay = ParseTime(time, "--daily") } }));
            triggers.AddRange((parse.GetValue(Weekly) ?? []).Select(weekly => new PlanTrigger { Weekly = ParseWeekly(weekly) }));
            if (parse.GetValue(OnDriveConnect))
            {
                triggers.Add(new PlanTrigger { DriveConnect = new DriveConnectTrigger() });
            }

            return triggers.Count > 0 ? triggers : null;
        }

        public bool HasRetention(ParseResult parse) => KeepOptions.Any(keep => parse.GetValue(keep) is not null);

        /// <summary><paramref name="baseline"/> with the counts the <c>--keep-*</c> options give.</summary>
        public ContractRetention Retention(ParseResult parse, ContractRetention baseline)
        {
            var retention = baseline.Clone();
            Apply(parse, KeepLast, value => retention.KeepLast = value, retention.ClearKeepLast);
            Apply(parse, KeepHourly, value => retention.KeepHourly = value, retention.ClearKeepHourly);
            Apply(parse, KeepDaily, value => retention.KeepDaily = value, retention.ClearKeepDaily);
            Apply(parse, KeepWeekly, value => retention.KeepWeekly = value, retention.ClearKeepWeekly);
            Apply(parse, KeepMonthly, value => retention.KeepMonthly = value, retention.ClearKeepMonthly);
            Apply(parse, KeepYearly, value => retention.KeepYearly = value, retention.ClearKeepYearly);
            return retention;
        }

        private static void Apply(ParseResult parse, Option<string?> option, Action<uint> set, Action unlimited)
        {
            switch (parse.GetValue(option))
            {
                case null:
                    return;
                case var text when text.Equals("all", StringComparison.OrdinalIgnoreCase) || text.Equals("unlimited", StringComparison.OrdinalIgnoreCase):
                    unlimited();
                    return;
                case var text when uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count):
                    set(count);
                    return;
                case var text:
                    throw CliException.Usage($"{option.Name} takes a number or 'all', not '{text}'.");
            }
        }

        private static Option<string?> Keep(string name, string description) => new(name)
        {
            Description = $"{description}; 0 turns the rule off, 'all' keeps every one.",
            HelpName = "count|all",
        };

        private static TimeSpan ParseInterval(string text, string option = "--every")
        {
            var trimmed = text.Trim();
            if (trimmed.Length >= 2 && uint.TryParse(trimmed.AsSpan(0, trimmed.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0)
            {
                switch (char.ToLowerInvariant(trimmed[^1]))
                {
                    case 'm':
                        return TimeSpan.FromMinutes(count);
                    case 'h':
                        return TimeSpan.FromHours(count);
                }
            }

            throw CliException.Usage($"{option} takes minutes or hours, such as '30m' or '2h', not '{text}'.");
        }

        private static uint ParseTime(string text, string option) =>
            TimeOnly.TryParseExact(text.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                ? (uint)((time.Hour * 60) + time.Minute)
                : throw CliException.Usage($"{option} takes a 24-hour local time such as '21:30', not '{text}'.");

        private static WeeklyTrigger ParseWeekly(string text)
        {
            var at = text.IndexOf('@', StringComparison.Ordinal);
            if (at <= 0)
            {
                throw CliException.Usage($"--weekly takes days and a time, such as 'mon,thu@08:15', not '{text}'.");
            }

            var weekly = new WeeklyTrigger { MinuteOfDay = ParseTime(text[(at + 1)..], "--weekly") };
            foreach (var day in text[..at].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var index = Array.FindIndex(DayNames, name => day.StartsWith(name, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                {
                    throw CliException.Usage($"--weekly: '{day}' is not a day; use mon, tue, wed, thu, fri, sat or sun.");
                }

                weekly.Days.Add((Weekday)(index + 1));
            }

            return weekly;
        }
    }
}
