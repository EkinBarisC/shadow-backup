using System.CommandLine;
using System.Globalization;

using ShadowBackup.Contracts;

namespace ShadowBackup.Cli.Commands;

/// <summary><c>ls</c>: list the files and folders of a Snapshot.</summary>
internal static class LsCommand
{
    public static Command Create(CliHost host, GlobalOptions globals)
    {
        var snapshot = new Argument<string>("snapshot")
        {
            Description = "Snapshot ID, or a prefix of one that matches exactly one snapshot.",
        };
        var path = new Argument<string?>("path")
        {
            Description = @"Folder inside the snapshot to list, starting at a top-level entry (for example Documents\reports). Defaults to the top level.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var recursive = new Option<bool>("--recursive", "-R")
        {
            Description = "List everything below the folder, not only its direct children.",
        };
        var json = new Option<bool>("--json")
        {
            Description = "Write the listing as JSON to standard output.",
        };
        var command = new Command("ls", "List the files and folders of a snapshot.") { snapshot, path, recursive, json };
        CommandAction.Set(command, host, globals, async (context, cancellationToken) =>
        {
            var request = new TreeListRequest(context.ParseResult.GetValue(snapshot)!)
            {
                Path = context.ParseResult.GetValue(path),
                Recursive = context.ParseResult.GetValue(recursive),
            };

            // Unless --offline, the repository is browsed through the service, which lists only a snapshot the caller may see.
            TreeListing listing;
            if (await context.ResolveServiceRepositoryAsync(cancellationToken).ConfigureAwait(false) is { } registered)
            {
                listing = await BrowseInServiceAsync(context, registered, request, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var repository = await context.OpenRepositoryAsync(cancellationToken).ConfigureAwait(false);
                listing = await repository.ListTreeAsync(request, cancellationToken).ConfigureAwait(false);
            }

            if (context.ParseResult.GetValue(json))
            {
                await context.Host.Output.WriteLineAsync(ToJson(request, listing)).ConfigureAwait(false);
            }
            else
            {
                var rows = listing.Entries.Select(entry => new[]
                {
                    TypeName(entry.Type),
                    entry.Size is { } size ? BackupCommand.Bytes(size) : "-",
                    entry.Mtime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "-",
                    entry.LinkTarget is { } target ? $"{entry.Path} -> {target}" : entry.Path,
                });
                await TextTable.WriteAsync(context.Host.Output, header: null, rows, rightAligned: [1]).ConfigureAwait(false);
            }

            return ExitCode.Success;
        });
        return command;
    }

    /// <summary>Entries per <c>Browse</c> page: well inside gRPC's message limit however long the paths are.</summary>
    private const uint PageSize = 5000;

    /// <summary>The listing through the service, a page at a time, so a folder of any size fits the message limit.</summary>
    private static async Task<TreeListing> BrowseInServiceAsync(
        CommandContext context, string repository, TreeListRequest request, CancellationToken cancellationToken)
    {
        using var channel = context.CreateServiceChannel();
        var client = new Contracts.Snapshots.SnapshotsClient(channel);
        var entries = new List<TreeEntry>();
        var snapshotId = request.SnapshotId;
        var cursor = string.Empty;
        do
        {
            var reply = await client.BrowseAsync(
                new BrowseSnapshotRequest
                {
                    Repository = repository,
                    Snapshot = snapshotId,
                    Path = request.Path ?? string.Empty,
                    Recursive = request.Recursive,
                    PageSize = PageSize,
                    Cursor = cursor,
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // Later pages name the snapshot by its full ID, so they continue the same listing.
            snapshotId = reply.SnapshotId;
            cursor = reply.NextCursor;
            entries.AddRange(reply.Entries.Select(entry => new TreeEntry(
                entry.Path,
                entry.Type switch
                {
                    SnapshotEntryType.Dir => TreeEntryType.Dir,
                    SnapshotEntryType.Symlink => TreeEntryType.Symlink,
                    SnapshotEntryType.Junction => TreeEntryType.Junction,
                    _ => TreeEntryType.File,
                },
                entry.HasSize ? entry.Size : null,
                entry.Mtime?.ToDateTimeOffset())
            {
                LinkTarget = entry.LinkTarget.Length > 0 ? entry.LinkTarget : null,
            }));
        }
        while (cursor.Length > 0);

        return new TreeListing(snapshotId, entries);
    }

    /// <summary>
    /// The <c>--json</c> shape:
    /// <c>{ snapshot, path, recursive, entries: [ { path, type: "file" | "dir" | "symlink" | "junction", size | null, mtime | null, linkTarget | null } ] }</c>,
    /// entries depth-first with names sorted ordinally. Keep it stable: scripts depend on it.
    /// </summary>
    private static string ToJson(TreeListRequest request, TreeListing listing) => CliJson.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("snapshot", listing.SnapshotId);
        writer.WriteString("path", request.Path ?? "");
        writer.WriteBoolean("recursive", request.Recursive);
        writer.WriteStartArray("entries");
        foreach (var entry in listing.Entries)
        {
            writer.WriteStartObject();
            writer.WriteString("path", entry.Path);
            writer.WriteString("type", TypeName(entry.Type));
            if (entry.Size is { } size)
            {
                writer.WriteNumber("size", size);
            }
            else
            {
                writer.WriteNull("size");
            }

            if (entry.Mtime is { } mtime)
            {
                writer.WriteString("mtime", mtime);
            }
            else
            {
                writer.WriteNull("mtime");
            }

            if (entry.LinkTarget is { } target)
            {
                writer.WriteString("linkTarget", target);
            }
            else
            {
                writer.WriteNull("linkTarget");
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    });

    private static string TypeName(TreeEntryType type) => type switch
    {
        TreeEntryType.Dir => "dir",
        TreeEntryType.Symlink => "symlink",
        TreeEntryType.Junction => "junction",
        _ => "file",
    };
}
