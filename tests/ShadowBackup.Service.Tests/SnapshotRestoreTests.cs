using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// CLI <c>snapshots</c>, <c>ls</c> and <c>restore</c> against a registered repository go through the service with M1's
/// output and exit codes, and respect ownership (ADR 0008): a standard user sees and restores only their own snapshots,
/// unowned snapshots are an administrator's, a restore writes as the caller, and only administrators restore ACLs. Each
/// role-specific test skips when the runner has the other role.
/// </summary>
public sealed partial class SnapshotRestoreTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string CurrentSid => WindowsIdentity.GetCurrent().User!.Value;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Snapshots_and_ls_through_the_service_write_exactly_what_the_offline_CLI_writes()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var source = CreateSource("Documents");
        var id = await BackUpAsync(service, source);
        var offline = service.Cli().WithPassword(Password);

        string[][] commands =
        [
            ["snapshots"],
            ["snapshots", "--json"],
            ["snapshots", "--path", source, "--tag", "daily", "--json"],
            ["snapshots", "--tag", "weekly"],
            ["ls", id[..8]],
            ["ls", id[..8], "Documents", "-R", "--json"],
        ];
        foreach (var command in commands)
        {
            var viaService = await service.Cli().RunAsync([.. command, "--repo", "laptop"]);
            var inProcess = await offline.RunAsync([.. command, "--repo", path]);

            Assert.Equal(ExitCode.Success, viaService.ExitCode);
            Assert.Equal(string.Empty, viaService.Error);
            Assert.Equal(inProcess.Output, viaService.Output);
        }

        var listed = JsonDocument.Parse((await service.Cli().RunAsync("snapshots", "--json", "--repo", "laptop")).Output).RootElement;
        Assert.Equal(id, Assert.Single(listed.EnumerateArray()).GetProperty("id").GetString());
        var reply = await service.SnapshotsClient().ListAsync(new ListSnapshotsRequest { Repository = "laptop" }, cancellationToken: Ct);
        Assert.Equal(CurrentSid, Assert.Single(reply.Snapshots).OwnerSid);
    }

    [Fact]
    public async Task Ls_of_a_missing_folder_or_snapshot_fails_with_the_M1_message()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var id = await BackUpAsync(service, CreateSource("Documents"));

        var missingFolder = await service.Cli().RunAsync("ls", id[..8], "Documents\\nowhere", "--repo", "laptop");
        var missingSnapshot = await service.Cli().RunAsync("ls", "abcdef", "--repo", "laptop");
        var notAnId = await service.Cli().RunAsync("ls", "latest", "--repo", "laptop");

        Assert.Equal(ExitCode.Failure, missingFolder.ExitCode);
        Assert.Equal($"error: The snapshot has no folder or file 'Documents\\nowhere'.{Environment.NewLine}", missingFolder.Error);
        Assert.Equal($"error: No snapshot matches 'abcdef'.{Environment.NewLine}", missingSnapshot.Error);
        Assert.Equal($"error: 'latest' is not a snapshot ID.{Environment.NewLine}", notAnId.Error);
    }

    [Fact]
    public async Task Restore_through_the_service_restores_the_files_with_the_M1_output_and_is_recorded_in_run_history()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var id = await BackUpAsync(service, CreateSource("Documents"));
        var target = _temp.Combine("restored");

        var result = await service.Cli().RunAsync("restore", id[..8], "--target", target, "--repo", "laptop");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Equal(string.Empty, result.Error);
        Assert.Equal(
            $"Restored snapshot {id} to {target}{Environment.NewLine}Files: 2  Folders: 2  Written: 9 B  Skipped: 0  Kept both: 0  Failed: 0{Environment.NewLine}",
            result.Output);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(target, "Documents", "a.txt")));
        Assert.Equal("beta", File.ReadAllText(Path.Combine(target, "Documents", "sub", "b.txt")));

        var run = (await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs[0];
        Assert.Equal(RunKind.Restore, run.Kind);
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(CurrentSid, run.OwnerSid);
        Assert.Equal(id, run.SnapshotId);
        Assert.Equal(target, run.Target);
        Assert.Equal(2, run.RestoreSummary.Files);
        Assert.Equal(9, run.RestoreSummary.BytesWritten);
        Assert.Null(run.Summary);

        var runs = await service.Cli().RunAsync("runs");
        var json = JsonDocument.Parse((await service.Cli().RunAsync("runs", "--json")).Output).RootElement[0];
        Assert.Contains("restore", runs.Output, StringComparison.Ordinal);
        Assert.Contains("2 files, 2 folders, wrote 9 B, 0 skipped, 0 kept both, 0 failed, 0 warnings", runs.Output, StringComparison.Ordinal);
        Assert.Equal("restore", json.GetProperty("kind").GetString());
        Assert.Equal(target, json.GetProperty("target").GetString());
        Assert.Equal(9, json.GetProperty("restoreSummary").GetProperty("bytesWritten").GetInt64());

        var attached = await service.Cli().RunAsync("runs", "attach", run.Id);
        Assert.Equal(ExitCode.Success, attached.ExitCode);
        Assert.Equal(result.Output, attached.Output);
    }

    [Fact]
    public async Task Restore_of_selected_paths_with_a_conflict_policy_merges_into_an_existing_folder()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var id = await BackUpAsync(service, CreateSource("Documents"));
        var target = _temp.Combine("restored");
        Directory.CreateDirectory(Path.Combine(target, "Documents"));
        File.WriteAllText(Path.Combine(target, "Documents", "a.txt"), "mine");

        var result = await service.Cli().RunAsync(
            "restore", id[..8], "--target", target, "--path", "Documents/a.txt", "--path", "Documents/sub", "--conflict", "skip", "--repo", "laptop");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains("Files: 1  Folders: 1  Written: 4 B  Skipped: 1  Kept both: 0  Failed: 0", result.Output, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(target, "Documents", "a.txt")));
        Assert.Equal("beta", File.ReadAllText(Path.Combine(target, "Documents", "sub", "b.txt")));
        var run = (await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs[0];
        Assert.Equal(["Documents/a.txt", "Documents/sub"], run.Sources);
    }

    [Fact]
    public async Task A_file_kept_both_is_counted_as_written_alongside_and_not_as_skipped()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var id = await BackUpAsync(service, CreateSource("Documents"));
        var target = _temp.Combine("restored");
        Directory.CreateDirectory(Path.Combine(target, "Documents"));
        File.WriteAllText(Path.Combine(target, "Documents", "a.txt"), "mine");

        using var call = service.RunsClient().Restore(
            new StartRestoreRequest { Repository = "laptop", Snapshot = id, Target = target, Conflicts = RestoreConflictPolicy.KeepBoth },
            cancellationToken: Ct);
        var ended = (await ReadToEndAsync(call.ResponseStream))[^1].Ended;

        Assert.Equal(RunStatus.Succeeded, ended.Status);
        Assert.Equal(1, ended.RestoreSummary.FilesKeptBoth);
        Assert.Equal(0, ended.RestoreSummary.FilesSkipped);
        Assert.Equal(2, ended.RestoreSummary.Files);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(target, "Documents", "a (1).txt")));
        var recorded = await service.RunsClient().GetAsync(new GetRunRequest { RunId = ended.Id }, cancellationToken: Ct);
        Assert.Equal(1, recorded.Run.RestoreSummary.FilesKeptBoth);

        // The CLI shows it wherever it shows the other restore counts: attach, the runs list, and runs --json.
        var attached = await service.Cli().RunAsync("runs", "attach", ended.Id);
        Assert.Contains("Skipped: 0  Kept both: 1  Failed: 0", attached.Output, StringComparison.Ordinal);
        Assert.Contains("0 skipped, 1 kept both, 0 failed", (await service.Cli().RunAsync("runs")).Output, StringComparison.Ordinal);
        var json = JsonDocument.Parse((await service.Cli().RunAsync("runs", "--json")).Output).RootElement[0];
        Assert.Equal(1, json.GetProperty("restoreSummary").GetProperty("filesKeptBoth").GetInt64());
    }

    [Fact]
    public async Task A_file_held_open_by_another_process_is_left_as_it_is_with_the_file_in_use_warning_and_not_counted_as_skipped()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var id = await BackUpAsync(service, CreateSource("Documents"));
        var target = _temp.Combine("restored");
        Directory.CreateDirectory(Path.Combine(target, "Documents"));
        var held = Path.Combine(target, "Documents", "a.txt");
        File.WriteAllText(held, "mine");

        List<RunEvent> events;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            events = await RestoreAsync(service.RunsClient(), id, target);
        }

        var warning = Assert.Single(events, e => e.EventCase == RunEvent.EventOneofCase.Warning).Warning;
        Assert.Equal(ServiceMessageCodes.FileInUse, warning.Code);
        Assert.Equal(Path.Combine("Documents", "a.txt"), warning.Path);
        var ended = events[^1].Ended;
        Assert.Equal(RunStatus.CompletedWithWarnings, ended.Status);
        Assert.Equal(0, ended.RestoreSummary.FilesSkipped);
        Assert.Equal(0, ended.RestoreSummary.FilesFailed);
        Assert.Equal("mine", File.ReadAllText(held));
    }

    [Fact]
    public async Task Restore_into_a_folder_that_is_not_empty_is_refused_with_the_M1_message()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var id = await BackUpAsync(service, CreateSource("Documents"));
        var target = _temp.Combine("busy");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");

        var result = await service.Cli().RunAsync("restore", id[..8], "--target", target, "--repo", "laptop");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Equal(
            $"error: The restore target '{target}' is not an empty folder. Choose a conflict policy to restore into it. "
            + $"Use --conflict skip, overwrite or keep-both.{Environment.NewLine}",
            result.Error);
    }

    [Fact]
    public async Task Restore_of_a_path_the_snapshot_lacks_fails_the_run_with_the_M1_message()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var id = await BackUpAsync(service, CreateSource("Documents"));

        var result = await service.Cli().RunAsync("restore", id[..8], "--target", _temp.Combine("out"), "--path", "Nowhere", "--repo", "laptop");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Equal($"error: Snapshot {id} does not contain 'Nowhere'.{Environment.NewLine}", result.Error);
        Assert.Equal(string.Empty, result.Output);
        var run = (await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs[0];
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Null(run.RestoreSummary);
    }

    [Fact]
    public async Task Restore_streams_progress_and_can_be_cancelled_and_is_recorded_Cancelled()
    {
        var gate = GatedFileSystem.ForFileNamed("marked.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = CreateSource("Documents");
        var marked = Path.Combine(source, "marked.txt");
        File.WriteAllText(marked, "downloaded");
        File.WriteAllText(marked + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

        // Written directly: a backup through the service would wait at the gate too.
        var id = await PlantSnapshotAsync(_temp.Combine("repo"), source, CurrentSid);

        using var call = service.RunsClient().Restore(
            new StartRestoreRequest { Repository = "laptop", Snapshot = id, Target = _temp.Combine("restored") }, cancellationToken: Ct);
        var started = await NextAsync(call.ResponseStream);
        await gate.Reached.WaitAsync(Ct);
        var cancel = await service.Cli().RunAsync("runs", "cancel", started.Started.Id[..8]);
        var events = await ReadToEndAsync(call.ResponseStream);

        Assert.Equal(RunKind.Restore, started.Started.Kind);
        Assert.Equal(RunStatus.Running, started.Started.Status);
        Assert.Equal(ExitCode.Success, cancel.ExitCode);
        Assert.Contains(events, e => e.EventCase == RunEvent.EventOneofCase.RestoreProgress && e.RestoreProgress.FilesTotal == 3);
        var ended = events[^1].Ended;
        Assert.Equal(RunStatus.Cancelled, ended.Status);
        var recorded = await service.RunsClient().GetAsync(new GetRunRequest { RunId = ended.Id }, cancellationToken: Ct);
        Assert.Equal(RunStatus.Cancelled, recorded.Run.Status);
        Assert.Equal(RunKind.Restore, recorded.Run.Kind);
    }

    [Fact]
    public async Task A_slow_restore_with_its_output_redirected_writes_no_progress_lines()
    {
        var gate = GatedFileSystem.ForFileNamed("marked.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = CreateSource("Documents");
        var marked = Path.Combine(source, "marked.txt");
        File.WriteAllText(marked, "downloaded");
        File.WriteAllText(marked + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        var id = await PlantSnapshotAsync(_temp.Combine("repo"), source, CurrentSid);

        var restore = service.Cli().RunAsync("restore", id[..8], "--target", _temp.Combine("restored"), "--repo", "laptop");
        await gate.Reached.WaitAsync(Ct);

        // A terminal gets a progress line at most once a second: hold the restore longer than that.
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        gate.Release();
        var result = await restore;

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Equal(string.Empty, result.Error);
    }

    [Fact]
    public async Task Ctrl_C_in_the_CLI_cancels_the_restore_in_the_service()
    {
        var gate = GatedFileSystem.ForFileNamed("marked.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = CreateSource("Documents");
        var marked = Path.Combine(source, "marked.txt");
        File.WriteAllText(marked, "downloaded");
        File.WriteAllText(marked + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

        // Written directly: a backup through the service would wait at the gate too.
        var id = await PlantSnapshotAsync(_temp.Combine("repo"), source, CurrentSid);
        using var ctrlC = new CancellationTokenSource();

        var restore = service.Cli().WithInterrupt(ctrlC.Token).RunAsync("restore", id[..8], "--target", _temp.Combine("restored"), "--repo", "laptop");
        await gate.Reached.WaitAsync(Ct);
        await ctrlC.CancelAsync();
        var result = await restore;

        Assert.Equal(ExitCode.Cancelled, result.ExitCode);
        Assert.Contains($"Partly restored snapshot {id}", result.Output, StringComparison.Ordinal);
        Assert.Contains("error: Cancelled.", result.Error, StringComparison.Ordinal);
        Assert.Equal(RunStatus.Cancelled, (await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs[0].Status);
    }

    [Fact]
    public async Task Restore_writes_as_the_caller_so_a_target_the_caller_cannot_write_to_fails_although_the_service_could()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var id = await BackUpAsync(service, CreateSource("Documents"));
        var target = _temp.Combine("guarded");
        RestrictedCaller.DenyToRestrictedCallers(target);
        using var restricted = RestrictedCaller.Create();
        using var channel = restricted.CreateChannel(service.PipeName);

        var events = await RestoreAsync(new Contracts.Runs.RunsClient(channel), id, target);

        var ended = events[^1].Ended;
        Assert.NotEqual(RunStatus.Succeeded, ended.Status);
        Assert.Equal(CurrentSid, ended.OwnerSid);
        Assert.Contains("denied", ended.Error + string.Concat(events.Where(e => e.EventCase == RunEvent.EventOneofCase.Warning).Select(e => e.Warning.Message)), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target, "*", SearchOption.AllDirectories));

        // The same restore by the unrestricted account (as the service process runs) writes there.
        var unrestricted = await RestoreAsync(service.RunsClient(), id, target);
        Assert.Equal(RunStatus.Succeeded, unrestricted[^1].Ended.Status);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(target, "Documents", "a.txt")));
    }

    [Fact]
    public async Task A_standard_user_sees_only_their_own_snapshots_and_is_refused_others_and_unowned_ones()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var source = CreateSource("Documents");
        var mine = await BackUpAsync(service, source);
        var theirs = await PlantSnapshotAsync(path, source, OtherSid);
        var unowned = await PlantSnapshotAsync(path, source, ownerSid: null);

        var list = await service.Cli().RunAsync("snapshots", "--json", "--repo", "laptop");
        var lsTheirs = await service.Cli().RunAsync("ls", theirs, "--repo", "laptop");
        var lsUnowned = await service.Cli().RunAsync("ls", unowned, "--repo", "laptop");
        var lsTheirsByPrefix = await service.Cli().RunAsync("ls", theirs[..12], "--repo", "laptop");
        var restoreTheirs = await service.Cli().RunAsync("restore", theirs, "--target", _temp.Combine("out1"), "--repo", "laptop");
        var restoreUnowned = await service.Cli().RunAsync("restore", unowned, "--target", _temp.Combine("out2"), "--repo", "laptop");

        var listed = JsonDocument.Parse(list.Output).RootElement.EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();
        Assert.Equal([mine], listed);
        Assert.Equal(ExitCode.Failure, lsTheirs.ExitCode);
        Assert.Contains($"Permission denied: snapshot {theirs[..8]} belongs to another account", lsTheirs.Error, StringComparison.Ordinal);
        Assert.Contains($"Permission denied: snapshot {unowned[..8]} has no owner", lsUnowned.Error, StringComparison.Ordinal);
        Assert.Equal($"error: No snapshot matches '{theirs[..12]}'.{Environment.NewLine}", lsTheirsByPrefix.Error);
        Assert.Contains("Permission denied", restoreTheirs.Error, StringComparison.Ordinal);
        Assert.Contains("Permission denied", restoreUnowned.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_temp.Combine("out1")));
        Assert.DoesNotContain((await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs, r => r.Kind == RunKind.Restore);
    }

    [Fact]
    public async Task An_administrator_sees_restores_and_browses_every_snapshot_including_unowned_ones()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var source = CreateSource("Documents");
        var mine = await BackUpAsync(service, source);
        var theirs = await PlantSnapshotAsync(path, source, OtherSid);
        var unowned = await PlantSnapshotAsync(path, source, ownerSid: null);

        var list = await service.SnapshotsClient().ListAsync(new ListSnapshotsRequest { Repository = "laptop" }, cancellationToken: Ct);
        var lsTheirs = await service.Cli().RunAsync("ls", theirs[..8], "--repo", "laptop");
        var restoreUnowned = await service.Cli().RunAsync("restore", unowned[..8], "--target", _temp.Combine("out"), "--repo", "laptop");

        Assert.Equal(new[] { mine, theirs, unowned }.Order(), list.Snapshots.Select(s => s.Id).Order());
        Assert.Contains(list.Snapshots, s => s.Id == unowned && s.OwnerSid.Length == 0);
        Assert.Equal(ExitCode.Success, lsTheirs.ExitCode);
        Assert.Equal(ExitCode.Success, restoreUnowned.ExitCode);
        Assert.Equal("alpha", File.ReadAllText(_temp.Combine("out", "Documents", "a.txt")));
    }

    [Fact]
    public async Task A_standard_user_is_refused_the_ACL_restore_option_with_a_permission_error()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var id = await BackUpAsync(service, CreateSource("Documents"));
        var target = _temp.Combine("restored");

        var result = await service.Cli().RunAsync("restore", id[..8], "--target", target, "--restore-acls", "--repo", "laptop");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("error: Permission denied: Restoring the stored permissions (owner, group and ACL) requires an administrator", result.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(target));
        Assert.DoesNotContain(
            (await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs, run => run.Kind == RunKind.Restore);
    }

    [Fact]
    public async Task An_administrator_restores_the_stored_ACLs_when_asked()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = CreateSource("Documents");
        var file = new FileInfo(Path.Combine(source, "a.txt"));
        var backupOperators = new SecurityIdentifier(WellKnownSidType.BuiltinBackupOperatorsSid, null);
        var security = file.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(backupOperators, FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(security);
        var id = await BackUpAsync(service, source);
        var plain = _temp.Combine("plain");
        var withAcls = _temp.Combine("with-acls");

        var withoutOption = await service.Cli().RunAsync("restore", id[..8], "--target", plain, "--repo", "laptop");
        var withOption = await service.Cli().RunAsync("restore", id[..8], "--target", withAcls, "--restore-acls", "--repo", "laptop");

        Assert.Equal(ExitCode.Success, withoutOption.ExitCode);
        Assert.Equal(ExitCode.Success, withOption.ExitCode);
        Assert.False(HasExplicitRule(Path.Combine(plain, "Documents", "a.txt"), backupOperators));
        Assert.True(HasExplicitRule(Path.Combine(withAcls, "Documents", "a.txt"), backupOperators));
    }

    private static bool HasExplicitRule(string path, SecurityIdentifier sid) =>
        new FileInfo(path).GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>().Any(rule => rule.IdentityReference == sid);

    private static async Task<List<RunEvent>> RestoreAsync(Contracts.Runs.RunsClient client, string snapshot, string target)
    {
        using var call = client.Restore(
            new StartRestoreRequest
            {
                Repository = "laptop",
                Snapshot = snapshot,
                Target = target,
                Conflicts = RestoreConflictPolicy.Overwrite,
            },
            cancellationToken: Ct);
        return await ReadToEndAsync(call.ResponseStream);
    }

    private static async Task<string> BackUpAsync(ServiceTestHost service, string source)
    {
        var result = await service.Cli().RunAsync("backup", source, "--repo", "laptop", "--tag", "daily");
        Assert.Equal(ExitCode.Success, result.ExitCode);
        return SnapshotSaved().Match(result.Output).Groups[1].Value;
    }

    /// <summary>A snapshot of <paramref name="source"/> owned by <paramref name="ownerSid"/> (or unowned), written directly into the repository.</summary>
    private static async Task<string> PlantSnapshotAsync(string path, string source, string? ownerSid)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        repository.FileSystem = Windows.WindowsFileSystemMetadata.Instance;
        var result = await repository.BackupAsync(new BackupRequest([source]) { OwnerSid = ownerSid, ForceReread = true }, Ct);
        return result.SnapshotId ?? throw new InvalidOperationException($"The planted backup ended {result.Outcome}: {result.Error}");
    }

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta");
        return source;
    }

    private static async Task<RunEvent> NextAsync(IAsyncStreamReader<RunEvent> events)
    {
        Assert.True(await events.MoveNext(Ct), "The run's feed ended early.");
        return events.Current;
    }

    private static async Task<List<RunEvent>> ReadToEndAsync(IAsyncStreamReader<RunEvent> events)
    {
        var all = new List<RunEvent>();
        while (await events.MoveNext(Ct))
        {
            all.Add(events.Current);
        }

        return all;
    }

    [GeneratedRegex("Snapshot ([0-9a-f]{64}) saved")]
    private static partial Regex SnapshotSaved();
}
