using System.Text.Json;

using ShadowBackup.Storage;

namespace ShadowBackup.Cli.Tests;

public sealed class ListCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Snapshots_lists_time_host_paths_tags_plan_and_bytes_added()
    {
        using var temp = new TempDirectory();
        var fixture = await Fixture.CreateAsync(temp);

        var result = await fixture.Cli.RunAsync("snapshots");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        var lines = result.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Matches("^ID +Time +Host +Plan +Tags +Added +Paths$", lines[0]);
        Assert.StartsWith(fixture.Tagged.SnapshotId![..8] + " ", lines[1], StringComparison.Ordinal);
        Assert.Contains(Environment.MachineName, lines[1], StringComparison.Ordinal);
        Assert.Contains("daily,work", lines[1], StringComparison.Ordinal);
        Assert.Contains(fixture.Documents, lines[1], StringComparison.Ordinal);
        Assert.Contains("B ", lines[1], StringComparison.Ordinal);
        Assert.Contains("Work", lines[2], StringComparison.Ordinal);
        Assert.Equal("2 snapshots", lines[^1]);
    }

    [Fact]
    public async Task Snapshots_filters_by_tag_path_and_plan()
    {
        using var temp = new TempDirectory();
        var fixture = await Fixture.CreateAsync(temp);

        var byTag = await fixture.Cli.RunAsync("snapshots", "--tag", "daily", "--json");
        var byPlan = await fixture.Cli.RunAsync("snapshots", "--plan", "work", "--json");
        var byPath = await fixture.Cli.RunAsync("snapshots", "--path", fixture.Documents, "--json");
        var none = await fixture.Cli.RunAsync("snapshots", "--tag", "daily", "--plan", "work");

        Assert.Equal([fixture.Tagged.SnapshotId], Ids(byTag.Output));
        Assert.Equal([fixture.Planned.SnapshotId], Ids(byPlan.Output));
        Assert.Equal([fixture.Tagged.SnapshotId, fixture.Planned.SnapshotId], Ids(byPath.Output));
        Assert.Equal(ExitCode.Success, none.ExitCode);
        Assert.Contains("0 snapshots", none.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Snapshots_json_has_a_stable_shape()
    {
        using var temp = new TempDirectory();
        var fixture = await Fixture.CreateAsync(temp);

        var result = await fixture.Cli.RunAsync("snapshots", "--json");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        var snapshots = json.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, snapshots.Count);
        Assert.Equal(
            ["id", "time", "parent", "host", "plan", "paths", "tags", "outcome", "shadowCopy", "summary"],
            snapshots[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal(
            ["files", "dirs", "bytesRead", "bytesAdded", "warnings", "durationMs"],
            snapshots[0].GetProperty("summary").EnumerateObject().Select(p => p.Name));
        Assert.Equal(fixture.Tagged.SnapshotId, snapshots[0].GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, snapshots[0].GetProperty("parent").ValueKind);
        Assert.Equal(JsonValueKind.Null, snapshots[0].GetProperty("plan").ValueKind);
        Assert.Equal(["daily", "work"], snapshots[0].GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal([fixture.Documents], snapshots[0].GetProperty("paths").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("succeeded", snapshots[0].GetProperty("outcome").GetString());
        Assert.Equal(fixture.Tagged.Summary.BytesAdded, snapshots[0].GetProperty("summary").GetProperty("bytesAdded").GetInt64());
        Assert.Equal(2, snapshots[0].GetProperty("summary").GetProperty("files").GetInt64());
        Assert.Equal(Environment.MachineName, snapshots[0].GetProperty("host").GetString());
        Assert.True(DateTimeOffset.TryParse(snapshots[0].GetProperty("time").GetString(), out _));
        var plan = snapshots[1].GetProperty("plan");
        Assert.Equal(["id", "name"], plan.EnumerateObject().Select(p => p.Name));
        Assert.Equal(fixture.PlanId, plan.GetProperty("id").GetGuid());
        Assert.Equal("Work", plan.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Ls_lists_the_top_level_a_folder_or_everything_recursively()
    {
        using var temp = new TempDirectory();
        var fixture = await Fixture.CreateAsync(temp);
        var id = fixture.Tagged.SnapshotId![..8];

        var top = await fixture.Cli.RunAsync("ls", id);
        var folder = await fixture.Cli.RunAsync("ls", id, "Documents");
        var recursive = await fixture.Cli.RunAsync("ls", id, "--recursive");

        Assert.Equal(ExitCode.Success, top.ExitCode);
        Assert.Equal(["Documents"], Paths(top.Output));
        Assert.Equal([@"Documents\a.txt", @"Documents\sub"], Paths(folder.Output));
        Assert.Equal([@"Documents", @"Documents\a.txt", @"Documents\sub", @"Documents\sub\b.txt"], Paths(recursive.Output));
        Assert.Matches(@"^file +5 B +\d{4}-\d\d-\d\d \d\d:\d\d:\d\d +Documents\\a\.txt$", folder.Output.Split(Environment.NewLine)[0]);
        Assert.Matches(@"^dir +- +\d{4}-\d\d-\d\d \d\d:\d\d:\d\d +Documents\\sub$", folder.Output.Split(Environment.NewLine)[1]);
    }

    [Fact]
    public async Task Ls_json_has_a_stable_shape()
    {
        using var temp = new TempDirectory();
        var fixture = await Fixture.CreateAsync(temp);

        var result = await fixture.Cli.RunAsync("ls", fixture.Tagged.SnapshotId![..8], "Documents", "-R", "--json");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        Assert.Equal(["snapshot", "path", "recursive", "entries"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(fixture.Tagged.SnapshotId, root.GetProperty("snapshot").GetString());
        Assert.Equal("Documents", root.GetProperty("path").GetString());
        Assert.True(root.GetProperty("recursive").GetBoolean());
        var entries = root.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal([@"Documents\a.txt", @"Documents\sub", @"Documents\sub\b.txt"], entries.Select(e => e.GetProperty("path").GetString()));
        Assert.Equal(["path", "type", "size", "mtime", "linkTarget"], entries[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal("file", entries[0].GetProperty("type").GetString());
        Assert.Equal(5, entries[0].GetProperty("size").GetInt64());
        Assert.True(DateTimeOffset.TryParse(entries[0].GetProperty("mtime").GetString(), out _));
        Assert.Equal("dir", entries[1].GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, entries[1].GetProperty("size").ValueKind);
    }

    [Fact]
    public async Task Ls_of_a_missing_path_fails_with_a_clear_message()
    {
        using var temp = new TempDirectory();
        var fixture = await Fixture.CreateAsync(temp);

        var result = await fixture.Cli.RunAsync("ls", fixture.Tagged.SnapshotId!, "Nope");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("no folder or file 'Nope'", result.Error, StringComparison.Ordinal);
    }

    private static List<string?> Ids(string json)
    {
        using var document = JsonDocument.Parse(json);
        return [.. document.RootElement.EnumerateArray().Select(s => s.GetProperty("id").GetString())];
    }

    /// <summary>The last column of each text line of <c>ls</c>.</summary>
    private static List<string> Paths(string output) =>
        [.. output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split("  ", StringSplitOptions.RemoveEmptyEntries)[^1].Trim())];

    /// <summary>
    /// A repository with two snapshots of <c>Documents</c>: one tagged <c>daily</c>,<c>work</c>, one taken for plan <c>Work</c>
    /// (plans are written through the Core API; the CLI has no plans yet).
    /// </summary>
    private sealed record Fixture(CliRunner Cli, string Documents, Guid PlanId, BackupResult Tagged, BackupResult Planned)
    {
        public static async Task<Fixture> CreateAsync(TempDirectory temp)
        {
            var documents = temp.Combine("Documents");
            Directory.CreateDirectory(Path.Combine(documents, "sub"));
            await File.WriteAllTextAsync(Path.Combine(documents, "a.txt"), "alpha", Ct);
            await File.WriteAllTextAsync(Path.Combine(documents, "sub", "b.txt"), "beta", Ct);
            var repositoryPath = temp.Combine("repo");
            var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, repositoryPath).WithPassword("pw");
            Assert.Equal(ExitCode.Success, (await cli.RunAsync("init")).ExitCode);

            var repository = await Repository.OpenAsync(new LocalFileSystemBackend(repositoryPath), Credential.FromPassword("pw"), Ct);
            var planId = Guid.NewGuid();
            var tagged = await repository.BackupAsync(new BackupRequest([documents]) { Tags = ["daily", "work"] }, Ct);
            var planned = await repository.BackupAsync(new BackupRequest([documents]) { Plan = new SnapshotPlan(planId, "Work") }, Ct);
            return new Fixture(cli, documents, planId, tagged, planned);
        }
    }
}
