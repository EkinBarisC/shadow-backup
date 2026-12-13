using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace ShadowBackup.Cli.Tests;

public sealed partial class BackupRestoreCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Init_backup_and_restore_round_trip_a_folder()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "sub", "b.txt"), "beta", Ct);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        Assert.Equal(ExitCode.Success, (await cli.RunAsync("init")).ExitCode);

        var backup = await cli.RunAsync("backup", source);
        var snapshotId = SnapshotIdPattern().Match(backup.Output).Groups[1].Value;
        var restore = await cli.RunAsync("restore", snapshotId[..8], "--target", temp.Combine("restored"));

        Assert.Equal(ExitCode.Success, backup.ExitCode);
        Assert.Contains("Files: 2", backup.Output, StringComparison.Ordinal);
        Assert.Contains("Added:", backup.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, restore.ExitCode);
        Assert.Contains(snapshotId, restore.Output, StringComparison.Ordinal);
        Assert.Equal("alpha", await File.ReadAllTextAsync(temp.Combine("restored", "Documents", "a.txt"), Ct));
        Assert.Equal("beta", await File.ReadAllTextAsync(temp.Combine("restored", "Documents", "sub", "b.txt"), Ct));
    }

    [Fact]
    public async Task Backup_with_a_plan_records_it_and_each_backup_of_the_plan_has_the_previous_one_as_its_parent()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        await cli.RunAsync("init");

        var first = await cli.RunAsync("backup", source, "--plan", "Docs");
        await cli.RunAsync("backup", source);
        var second = await cli.RunAsync("backup", source, "--plan", "Docs");
        var listed = await cli.RunAsync("snapshots", "--plan", "Docs", "--json");

        Assert.Equal(ExitCode.Success, first.ExitCode);
        using var json = System.Text.Json.JsonDocument.Parse(listed.Output);
        var snapshots = json.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, snapshots.Count);
        Assert.All(snapshots, s => Assert.Equal("Docs", s.GetProperty("plan").GetProperty("name").GetString()));
        Assert.Equal(snapshots[0].GetProperty("plan").GetProperty("id").GetString(), snapshots[1].GetProperty("plan").GetProperty("id").GetString());
        Assert.Equal(snapshots[0].GetProperty("id").GetString(), snapshots[1].GetProperty("parent").GetString());
        Assert.Contains(snapshots[1].GetProperty("id").GetString()!, second.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_backup_that_cannot_write_to_the_repository_fails_with_the_error_and_saves_no_snapshot()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        Assert.Equal(ExitCode.Success, (await cli.RunAsync("init")).ExitCode);
        // A file where the pack folder belongs: every pack write fails.
        await File.WriteAllTextAsync(temp.Combine("repo", "data"), "in the way", Ct);

        var backup = await cli.RunAsync("backup", source);

        Assert.Equal(ExitCode.Failure, backup.ExitCode);
        Assert.Contains("error: The backup failed and no snapshot was saved: ", backup.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("saved", backup.Output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(temp.Combine("repo", "snapshots")));
    }

    [Fact]
    public async Task Backup_skips_paths_matching_exclude_options()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("app");
        Directory.CreateDirectory(Path.Combine(source, "node_modules"));
        await File.WriteAllTextAsync(Path.Combine(source, "main.js"), "main", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "debug.log"), "noise", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "node_modules", "dep.js"), "dep", Ct);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        await cli.RunAsync("init");

        var backup = await cli.RunAsync("backup", source, "--exclude", @"**\node_modules", "-e", "*.log");
        var snapshotId = SnapshotIdPattern().Match(backup.Output).Groups[1].Value;
        await cli.RunAsync("restore", snapshotId, "--target", temp.Combine("restored"));

        Assert.Equal(ExitCode.Success, backup.ExitCode);
        Assert.Equal(["main.js"], Directory.EnumerateFileSystemEntries(temp.Combine("restored", "app")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_backup_with_unreadable_files_completes_with_warnings_and_exit_code_3()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("src");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "locked.txt"), "x", Ct);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        await cli.RunAsync("init");

        CliResult result;
        using (new FileStream(Path.Combine(source, "locked.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await cli.RunAsync("backup", source);
        }

        Assert.Equal(ExitCode.CompletedWithWarnings, result.ExitCode);
        Assert.Contains("warning:", result.Error, StringComparison.Ordinal);
        Assert.Contains("locked.txt", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Backup_of_a_missing_source_fails_with_a_clear_message()
    {
        using var temp = new TempDirectory();
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        await cli.RunAsync("init");

        var result = await cli.RunAsync("backup", temp.Combine("nope"));

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("does not exist", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Backup_without_sources_and_restore_without_a_target_are_usage_errors()
    {
        var cli = new CliRunner().WithPassword("pw");

        Assert.Equal(ExitCode.UsageError, (await cli.RunAsync("backup", "-r", "x")).ExitCode);
        Assert.Equal(ExitCode.UsageError, (await cli.RunAsync("restore", "abcd", "-r", "x")).ExitCode);
    }

    [Fact]
    public async Task Restoring_an_unknown_snapshot_fails()
    {
        using var temp = new TempDirectory();
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        await cli.RunAsync("init");

        var result = await cli.RunAsync("restore", "abcdef", "--target", temp.Combine("restored"));

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("No snapshot matches", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_selects_paths_and_applies_the_conflict_policy()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "sub", "b.txt"), "beta", Ct);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        await cli.RunAsync("init");
        var snapshotId = SnapshotIdPattern().Match((await cli.RunAsync("backup", source)).Output).Groups[1].Value;
        var target = temp.Combine("restored");
        Directory.CreateDirectory(Path.Combine(target, "Documents"));
        await File.WriteAllTextAsync(Path.Combine(target, "Documents", "a.txt"), "mine", Ct);

        var refused = await cli.RunAsync("restore", snapshotId, "-t", target, "--path", "Documents/a.txt");
        var kept = await cli.RunAsync("restore", snapshotId, "-t", target, "--path", "Documents/a.txt", "--conflict", "keep-both");
        var skipped = await cli.RunAsync("restore", snapshotId, "-t", target, "-p", "Documents/a.txt", "-p", "Documents/sub", "--conflict", "skip");
        var missing = await cli.RunAsync("restore", snapshotId, "-t", target, "-p", "Documents/nope", "--conflict", "skip");
        var invalid = await cli.RunAsync("restore", snapshotId, "-t", target, "--conflict", "replace");

        Assert.Equal(ExitCode.Failure, refused.ExitCode);
        Assert.Contains("--conflict", refused.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, kept.ExitCode);
        Assert.Equal("alpha", await File.ReadAllTextAsync(Path.Combine(target, "Documents", "a (1).txt"), Ct));
        Assert.Contains("Skipped: 0  Kept both: 1  Failed: 0", kept.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, skipped.ExitCode);
        Assert.Contains("Skipped: 1", skipped.Output, StringComparison.Ordinal);
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(target, "Documents", "a.txt"), Ct));
        Assert.Equal("beta", await File.ReadAllTextAsync(Path.Combine(target, "Documents", "sub", "b.txt"), Ct));
        Assert.Equal(ExitCode.Failure, missing.ExitCode);
        Assert.Contains("Documents/nope", missing.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCode.UsageError, invalid.ExitCode);
    }

    [Fact]
    public async Task Restore_applies_the_stored_ACLs_only_with_restore_acls()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        var file = new FileInfo(Path.Combine(source, "a.txt"));
        await File.WriteAllTextAsync(file.FullName, "alpha", Ct);
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.Modify | FileSystemRights.ChangePermissions, AccessControlType.Allow));
        file.SetAccessControl(security);
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        await cli.RunAsync("init");
        var snapshotId = SnapshotIdPattern().Match((await cli.RunAsync("backup", source)).Output).Groups[1].Value;

        var plain = await cli.RunAsync("restore", snapshotId, "--target", temp.Combine("plain"));
        var withAcls = await cli.RunAsync("restore", snapshotId, "--target", temp.Combine("acls"), "--restore-acls");

        Assert.Equal(ExitCode.Success, plain.ExitCode);
        Assert.Equal(ExitCode.Success, withAcls.ExitCode);
        Assert.NotEqual(Sddl(file.FullName), Sddl(temp.Combine("plain", "Documents", "a.txt")));
        Assert.Equal(Sddl(file.FullName), Sddl(temp.Combine("acls", "Documents", "a.txt")));
    }

    private static string Sddl(string path) =>
        new FileInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);

    [Fact]
    public async Task Backup_skips_cloud_only_files_with_a_warning_unless_include_cloud_only_files_is_given()
    {
        using var temp = new TempDirectory();
        using var cloud = CloudSyncRoot.Create(temp.Combine("OneDrive"));
        cloud.AddCloudOnlyFile("in-the-cloud.txt", "from the cloud"u8.ToArray());
        var cli = new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, temp.Combine("repo")).WithPassword("pw");
        await cli.RunAsync("init");

        var skipped = await cli.RunAsync("backup", cloud.Path);
        var downloads = cloud.Downloads;
        var included = await cli.RunAsync("backup", cloud.Path, "--include-cloud-only-files");
        var snapshotId = SnapshotIdPattern().Match(included.Output).Groups[1].Value;
        await cli.RunAsync("restore", snapshotId, "--target", temp.Combine("restored"));

        Assert.Equal(ExitCode.CompletedWithWarnings, skipped.ExitCode);
        Assert.Contains("in-the-cloud.txt", skipped.Error, StringComparison.Ordinal);
        Assert.Equal(0, downloads);
        Assert.Equal(ExitCode.Success, included.ExitCode);
        Assert.Equal(1, cloud.Downloads);
        Assert.Equal("from the cloud", await File.ReadAllTextAsync(temp.Combine("restored", "OneDrive", "in-the-cloud.txt"), Ct));
    }

    [GeneratedRegex("Snapshot ([0-9a-f]{64}) saved")]
    private static partial Regex SnapshotIdPattern();
}
