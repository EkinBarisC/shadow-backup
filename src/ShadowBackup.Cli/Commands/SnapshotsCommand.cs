using System.CommandLine;
using System.Globalization;
using System.Text.Json;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>snapshots</c>: list the Snapshots in the repository, optionally filtered.</summary>
internal static class SnapshotsCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var paths = new Option<string[]>("--path")
        {
            Description = "Only snapshots whose sources include this path. Repeat to require several.",
            AllowMultipleArgumentsPerToken = false,
        };
        var tags = new Option<string[]>("--tag")
        {
            Description = "Only snapshots carrying this tag. Repeat to require several.",
            AllowMultipleArgumentsPerToken = false,
        };
        var plan = new Option<string?>("--plan")
        {
            Description = "Only snapshots of this plan (name or ID).",
        };
        var json = new Option<bool>("--json")
        {
            Description = "Write the list as JSON to standard output.",
        };
        var command = new Command("snapshots", "List snapshots with their time, host, plan, tags, bytes added and paths.")
        {
            paths, tags, plan, json,
        };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
            var filter = new SnapshotFilter
            {
                Paths = context.ParseResult.GetValue(paths) ?? [],
                Tags = context.ParseResult.GetValue(tags) ?? [],
                Plan = context.ParseResult.GetValue(plan),
            };

            var snapshots = await repository.ListSnapshotsAsync(filter, cancellationToken).ConfigureAwait(false);

            if (context.ParseResult.GetValue(json))
            {
                await context.Host.Output.WriteLineAsync(ToJson(snapshots)).ConfigureAwait(false);
            }
            else
            {
                await WriteTableAsync(context.Host.Output, snapshots).ConfigureAwait(false);
            }

            return ExitCode.Success;
        });
        return command;
    }

    private static async Task WriteTableAsync(TextWriter output, IReadOnlyList<SnapshotInfo> snapshots)
    {
        if (snapshots.Count > 0)
        {
            var rows = snapshots.Select(snapshot => new[]
            {
                snapshot.Id[..8],
                snapshot.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                snapshot.Host,
                snapshot.Plan?.Name ?? "-",
                snapshot.Tags.Count == 0 ? "-" : string.Join(',', snapshot.Tags),
                BackupCommand.Bytes(snapshot.Summary.BytesAdded),
                string.Join(", ", snapshot.Paths),
            });
            await TextTable.WriteAsync(output, ["ID", "Time", "Host", "Plan", "Tags", "Added", "Paths"], rows).ConfigureAwait(false);
        }

        await output.WriteLineAsync(snapshots.Count == 1 ? "1 snapshot" : $"{snapshots.Count} snapshots").ConfigureAwait(false);
    }

    /// <summary>
    /// The <c>--json</c> shape: an array, oldest first, of
    /// <c>{ id, time, parent, host, plan: { id, name } | null, paths, tags, outcome, shadowCopy, summary: { files, dirs, bytesRead, bytesAdded, warnings, durationMs } }</c>.
    /// Keep it stable: scripts depend on it.
    /// </summary>
    private static string ToJson(IReadOnlyList<SnapshotInfo> snapshots) => CliJson.Write(writer =>
    {
        writer.WriteStartArray();
        foreach (var snapshot in snapshots)
        {
            writer.WriteStartObject();
            writer.WriteString("id", snapshot.Id);
            writer.WriteString("time", snapshot.Time);
            writer.WriteString("parent", snapshot.Parent);
            writer.WriteString("host", snapshot.Host);
            if (snapshot.Plan is { } plan)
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

            WriteStrings(writer, "paths", snapshot.Paths);
            WriteStrings(writer, "tags", snapshot.Tags);
            writer.WriteString("outcome", snapshot.Outcome == RunOutcome.CompletedWithWarnings ? "completedWithWarnings" : "succeeded");
            writer.WriteBoolean("shadowCopy", snapshot.ShadowCopy);
            var summary = snapshot.Summary;
            writer.WriteStartObject("summary");
            writer.WriteNumber("files", summary.Files);
            writer.WriteNumber("dirs", summary.Dirs);
            writer.WriteNumber("bytesRead", summary.BytesRead);
            writer.WriteNumber("bytesAdded", summary.BytesAdded);
            writer.WriteNumber("warnings", summary.Warnings);
            writer.WriteNumber("durationMs", (long)summary.Duration.TotalMilliseconds);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    });

    private static void WriteStrings(Utf8JsonWriter writer, string name, IReadOnlyList<string> values)
    {
        writer.WriteStartArray(name);
        foreach (var value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }
}
