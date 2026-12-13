using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// CLI <c>backup</c> against a registered repository runs in the service as a Run with history: the same output and
/// exit codes as M1, live progress, attach, cancel, and run history with every warning.
/// </summary>
public sealed partial class BackupRunTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string CurrentSid => WindowsIdentity.GetCurrent().User!.Value;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Backup_into_a_registered_repository_runs_in_the_service_with_the_M1_output_and_records_the_owner()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);

        var result = await service.Cli().RunAsync("backup", source, "--repo", "laptop", "--tag", "daily");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Equal(string.Empty, result.Error);
        var snapshotId = SnapshotSaved().Match(result.Output).Groups[1].Value;
        Assert.Matches(@"Files: 2  Folders: 2  Read: \d+ B  Added: .+  Warnings: 0  Duration: \d+\.\d s", result.Output);

        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        var snapshot = Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct));
        Assert.Equal(snapshotId, snapshot.Id);
        Assert.Equal([source], snapshot.Paths);
        Assert.Equal(["daily"], snapshot.Tags);
        Assert.Equal(CurrentSid, snapshot.OwnerSid);
        Assert.False(snapshot.ShadowCopy);
    }

    [Fact]
    public async Task Relative_sources_are_resolved_by_the_CLI_not_the_service()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, source);

        var result = await service.Cli().RunAsync("backup", relative, "--repo", "laptop");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        var runs = await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct);
        Assert.Equal([source], Assert.Single(runs.Runs).Sources);
    }

    [Fact]
    public async Task A_backup_without_VSS_reads_live_files_and_completes_with_a_warning_naming_the_cause()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        var source = CreateSource("Documents");
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);

        var result = await service.Cli().RunAsync("backup", source, "--repo", "laptop");

        Assert.Equal(ExitCode.CompletedWithWarnings, result.ExitCode);
        Assert.Contains("warning: Read the live files, not a shadow copy", result.Error, StringComparison.Ordinal);
        Assert.Contains("Warnings: 1", result.Output, StringComparison.Ordinal);
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        Assert.False(Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct)).ShadowCopy);
    }

    [Fact]
    public async Task A_shadow_copy_fallback_in_a_service_run_is_logged_as_an_error_so_it_reaches_the_Event_Log()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        var source = CreateSource("Documents");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        await service.Cli().RunAsync("backup", source, "--repo", "laptop");
        var runId = Assert.Single((await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs).Id;
        await service.StopAsync();

        var logFile = Assert.Single(Directory.GetFiles(Path.Combine(service.DataDirectory, "logs"), "service-*.log"));
        var errors = File.ReadAllLines(logFile)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .Where(e => e.TryGetProperty("@l", out var level) && level.GetString() is "Error" or "Fatal")
            .ToList();
        Assert.Contains(errors, e =>
            e.TryGetProperty("RunId", out var id) && id.GetString() == runId
            && e.GetProperty("@mt").GetString()!.Contains("shadow copy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_elevated_service_reads_from_a_shadow_copy_and_records_shadowCopy_and_the_owner()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync();
        var source = CreateSource("Documents");
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);

        var result = await service.Cli().RunAsync("backup", source, "--repo", "laptop");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        var snapshot = Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct));
        Assert.True(snapshot.ShadowCopy);
        Assert.Equal(CurrentSid, snapshot.OwnerSid);
        Assert.Equal([source], snapshot.Paths);
    }

    [Fact]
    public async Task A_missing_source_fails_the_run_with_the_M1_message_and_records_it()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var missing = _temp.Combine("nowhere");

        var result = await service.Cli().RunAsync("backup", missing, "--repo", "laptop");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Equal($"error: Source '{missing}' does not exist.{Environment.NewLine}", result.Error);
        Assert.Equal(string.Empty, result.Output);
        var run = Assert.Single((await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Null(run.Summary);
        Assert.Equal(ServiceMessageCodes.SourceMissing, run.ErrorCode);
        Assert.Equal([missing], run.ErrorArgs);
    }

    [Fact]
    public async Task Backup_into_an_unknown_repository_says_so_and_records_no_run()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);

        var result = await service.Cli().RunAsync("backup", CreateSource("Documents"), "--repo", "nowhere");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("No repository named 'nowhere'", result.Error, StringComparison.Ordinal);
        Assert.Empty((await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs);
    }

    [Fact]
    public async Task A_repository_whose_key_was_forgotten_fails_the_run_with_a_clear_message()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await service.Cli().RunAsync("repo", "forget-key", "laptop");

        var result = await service.Cli().RunAsync("backup", CreateSource("Documents"), "--repo", "laptop");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("error: The service no longer holds the key of repository 'laptop'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Runs_lists_history_with_outcome_summary_and_duration_and_runs_show_lists_every_warning()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        var locked = Path.Combine(source, "locked.txt");
        File.WriteAllText(locked, "in use");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        CliResult backup;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            backup = await service.Cli().RunAsync("backup", source, "--repo", "laptop");
        }

        await service.Cli().RunAsync("backup", source, "--repo", "laptop");

        var table = await service.Cli().RunAsync("runs");
        var json = await service.Cli().RunAsync("runs", "--json");

        Assert.Equal(ExitCode.CompletedWithWarnings, backup.ExitCode);
        Assert.Contains($"warning: {locked}: Cannot read file", backup.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, table.ExitCode);
        Assert.Contains("Completed with warnings", table.Output, StringComparison.Ordinal);
        Assert.Contains("Succeeded", table.Output, StringComparison.Ordinal);
        Assert.Contains("3 files, 2 folders", table.Output, StringComparison.Ordinal);
        Assert.Contains("1 warning", table.Output, StringComparison.Ordinal);
        Assert.Contains("2 runs", table.Output, StringComparison.Ordinal);

        var runs = JsonDocument.Parse(json.Output).RootElement.EnumerateArray().ToList();
        Assert.Equal(2, runs.Count);
        Assert.Equal("succeeded", runs[0].GetProperty("status").GetString());
        var first = runs[1];
        Assert.Equal("completedWithWarnings", first.GetProperty("status").GetString());
        Assert.Equal("backup", first.GetProperty("kind").GetString());
        Assert.Equal("manual", first.GetProperty("trigger").GetString());
        Assert.Equal("laptop", first.GetProperty("repository").GetProperty("name").GetString());
        Assert.Equal(CurrentSid, first.GetProperty("ownerSid").GetString());
        Assert.Equal(1, first.GetProperty("warningCount").GetInt32());
        Assert.True(first.GetProperty("durationMs").GetInt64() >= 0);
        Assert.Equal(2, first.GetProperty("summary").GetProperty("files").GetInt64());
        Assert.Equal(SnapshotSaved().Match(backup.Output).Groups[1].Value, first.GetProperty("snapshotId").GetString());

        var id = first.GetProperty("id").GetString()!;
        var show = await service.Cli().RunAsync("runs", "show", id[..8]);
        var showJson = await service.Cli().RunAsync("runs", "show", id, "--json");

        Assert.Equal(ExitCode.Success, show.ExitCode);
        Assert.Contains("Status:     Completed with warnings", show.Output, StringComparison.Ordinal);
        Assert.Contains("1 warning", show.Output, StringComparison.Ordinal);
        Assert.Contains($"  {locked}: Cannot read file", show.Output, StringComparison.Ordinal);
        var warning = Assert.Single(JsonDocument.Parse(showJson.Output).RootElement.GetProperty("warnings").EnumerateArray());
        Assert.Equal(locked, warning.GetProperty("path").GetString());
        Assert.StartsWith("Cannot read file", warning.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Runs_show_for_an_unknown_run_says_so()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);

        var result = await service.Cli().RunAsync("runs", "show", "abcdef12");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("No run 'abcdef12'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Progress_is_streamed_and_another_CLI_can_attach_to_the_run_in_progress()
    {
        var gate = GatedFileSystem.ForFileNamed("slow.bin");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        var source = CreateSource("Documents");
        File.WriteAllBytes(Path.Combine(source, "slow.bin"), TestData.Random(100_000, 1));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        var started = await NextAsync(call.ResponseStream);
        await gate.Reached.WaitAsync(Ct);

        var attacher = service.Cli().WithProgress();
        var attach = attacher.RunAsync("runs", "attach", started.Started.Id[..8]);
        var status = await service.Cli().RunAsync("service", "status");

        // Released only once the attach follows the run: attaching after it ended replays only how it ended.
        await UntilAttachedAsync(attacher, started.Started.Id);
        gate.Release();
        var attached = await attach;
        var events = await ReadToEndAsync(call.ResponseStream);

        Assert.Equal(RunStatus.Running, started.Started.Status);
        Assert.Contains($"backup (run {started.Started.Id})", status.Output, StringComparison.Ordinal);
        Assert.Contains(events, e => e.EventCase == RunEvent.EventOneofCase.Progress && e.Progress.Files > 0);
        var ended = events[^1].Ended;
        Assert.Equal(RunStatus.Succeeded, ended.Status);
        Assert.Equal(3, ended.Summary.Files);

        Assert.Equal(ExitCode.Success, attached.ExitCode);
        Assert.Contains($"Snapshot {ended.SnapshotId} saved", attached.Output, StringComparison.Ordinal);
        Assert.Contains("Files: 3", attached.Output, StringComparison.Ordinal);
        Assert.Contains("3 files, 2 folders", attacher.ProgressText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Progress_carries_the_bytes_added_so_far_which_grow_to_the_summary_bytes_added()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        File.WriteAllBytes(Path.Combine(source, "big.bin"), TestData.Random(100_000, 2));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        var events = await ReadToEndAsync(call.ResponseStream);

        var added = events.Where(e => e.EventCase == RunEvent.EventOneofCase.Progress).Select(e => e.Progress.BytesAdded).ToList();
        var ended = events[^1].Ended;
        Assert.Equal(RunStatus.Succeeded, ended.Status);
        Assert.True(ended.Summary.BytesAdded > 0);
        Assert.True(added.Count > 1);
        Assert.Equal(added.Order(), added);
        Assert.True(added[0] < ended.Summary.BytesAdded);
        Assert.Equal(ended.Summary.BytesAdded, added[^1]);
    }

    [Fact]
    public async Task Progress_carries_the_counted_totals_while_the_backup_is_held_and_they_match_the_summary()
    {
        var gate = GatedFileSystem.ForFileNamed("slow.bin");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        var source = CreateSource("Documents");
        File.WriteAllBytes(Path.Combine(source, "slow.bin"), TestData.Random(100_000, 1));
        var sizes = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        await NextAsync(call.ResponseStream);
        await gate.Reached.WaitAsync(Ct);
        RunEvent counted;
        do
        {
            counted = await NextAsync(call.ResponseStream);
        }
        while (counted.EventCase != RunEvent.EventOneofCase.Progress || !counted.Progress.CountingFinished);

        gate.Release();
        var events = await ReadToEndAsync(call.ResponseStream);

        Assert.Equal((3L, sizes), (counted.Progress.TotalFiles, counted.Progress.TotalBytes));
        Assert.True(counted.Progress.BytesRead + counted.Progress.BytesReused < sizes, "The totals arrive while the run is held.");
        var ended = events[^1].Ended;
        Assert.Equal(RunStatus.Succeeded, ended.Status);
        Assert.Equal((ended.Summary.Files, ended.Summary.BytesRead), (counted.Progress.TotalFiles, counted.Progress.TotalBytes));
        var progress = events.Where(e => e.EventCase == RunEvent.EventOneofCase.Progress).Select(e => e.Progress).ToList();
        Assert.All(progress, p => Assert.Equal((3L, sizes, true), (p.TotalFiles, p.TotalBytes, p.CountingFinished)));
        Assert.Equal(sizes, progress[^1].BytesRead + progress[^1].BytesReused);
    }

    [Fact]
    public async Task The_totals_count_alternate_data_streams_so_the_progress_ends_at_them_on_every_run()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        var marked = Path.Combine(source, "marked.bin");
        File.WriteAllBytes(marked, TestData.Random(50_000, 3));
        File.WriteAllBytes(marked + ":Zone.Identifier", TestData.Random(20_000, 4));
        File.WriteAllBytes(source + ":folder.tag", TestData.Random(10_000, 5));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        foreach (var run in new[] { "first", "unchanged" })
        {
            using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
            var events = await ReadToEndAsync(call.ResponseStream);

            var ended = events[^1].Ended;
            Assert.Equal(RunStatus.Succeeded, ended.Status);
            var progress = events.Where(e => e.EventCase == RunEvent.EventOneofCase.Progress).Select(e => e.Progress).ToList();
            var last = progress[^1];
            Assert.True(last.CountingFinished, run);
            Assert.Equal(last.TotalBytes, last.BytesRead + last.BytesReused);
            Assert.All(progress.Where(p => p.CountingFinished), p => Assert.True(p.BytesRead + p.BytesReused <= p.TotalBytes, run));
            if (run == "first")
            {
                Assert.Equal(ended.Summary.BytesRead, last.TotalBytes);
            }
        }
    }

    [Fact]
    public async Task A_failure_while_counting_leaves_the_totals_unset_says_counting_failed_and_the_run_Succeeded()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(new CountBreakingFileSystem()));
        var source = CreateSource("Documents");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        var events = await ReadToEndAsync(call.ResponseStream);

        var ended = events[^1].Ended;
        Assert.Equal(RunStatus.Succeeded, ended.Status);
        Assert.Equal(0u, ended.Summary.Warnings);
        var progress = events.Where(e => e.EventCase == RunEvent.EventOneofCase.Progress).Select(e => e.Progress).ToList();
        Assert.NotEmpty(progress);
        Assert.All(progress, p => Assert.Equal((false, 0L, 0L), (p.CountingFinished, p.TotalFiles, p.TotalBytes)));
        Assert.True(progress[^1].CountingFailed);
        Assert.Equal(progress.SkipWhile(p => !p.CountingFailed), progress.Where(p => p.CountingFailed));
    }

    [Fact]
    public async Task Ctrl_C_while_attached_stops_watching_and_the_run_goes_on()
    {
        var gate = GatedFileSystem.ForFileNamed("slow.bin");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        var source = CreateSource("Documents");
        File.WriteAllBytes(Path.Combine(source, "slow.bin"), TestData.Random(100_000, 1));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        var id = (await NextAsync(call.ResponseStream)).Started.Id;
        await gate.Reached.WaitAsync(Ct);
        using var ctrlC = new CancellationTokenSource();

        var attacher = service.Cli().WithProgress().WithInterrupt(ctrlC.Token);
        var attach = attacher.RunAsync("runs", "attach", id);
        await UntilAttachedAsync(attacher, id);
        await ctrlC.CancelAsync();
        var detached = await attach;
        gate.Release();
        var events = await ReadToEndAsync(call.ResponseStream);

        Assert.Equal(ExitCode.Cancelled, detached.ExitCode);
        Assert.Contains($"Stopped watching run {id[..8]}; it goes on in the service.", detached.Error, StringComparison.Ordinal);
        Assert.Equal(RunStatus.Succeeded, events[^1].Ended.Status);
    }

    [Fact]
    public async Task Ctrl_C_before_the_attach_reaches_the_run_stops_watching_and_does_not_say_cancelled()
    {
        var gate = GatedFileSystem.ForFileNamed("slow.bin");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        var source = CreateSource("Documents");
        File.WriteAllBytes(Path.Combine(source, "slow.bin"), TestData.Random(100_000, 1));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        var id = (await NextAsync(call.ResponseStream)).Started.Id;
        await gate.Reached.WaitAsync(Ct);
        using var ctrlC = new CancellationTokenSource();
        await ctrlC.CancelAsync();

        var detached = await service.Cli().WithInterrupt(ctrlC.Token).RunAsync("runs", "attach", id);
        gate.Release();
        var events = await ReadToEndAsync(call.ResponseStream);

        Assert.Equal(ExitCode.Cancelled, detached.ExitCode);
        Assert.Contains($"Stopped watching run {id[..8]}; attaching does not cancel it.", detached.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Cancelled.", detached.Error, StringComparison.Ordinal);
        Assert.Equal(RunStatus.Succeeded, events[^1].Ended.Status);
    }

    /// <summary>Waits until <paramref name="attacher"/>'s <c>runs attach</c> follows run <paramref name="id"/> (the service named it).</summary>
    private static async Task UntilAttachedAsync(CliRunner attacher, string id)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!attacher.ProgressText.Contains($"Run {id[..8]} in the service", StringComparison.Ordinal))
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    [Fact]
    public async Task Attaching_to_a_finished_run_shows_how_it_ended()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var backup = await service.Cli().RunAsync("backup", CreateSource("Documents"), "--repo", "laptop");
        var run = Assert.Single((await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs);

        var attached = await service.Cli().RunAsync("runs", "attach", run.Id);

        Assert.Equal(ExitCode.Success, attached.ExitCode);
        Assert.Equal(SnapshotSaved().Match(backup.Output).Value, SnapshotSaved().Match(attached.Output).Value);
    }

    [Fact]
    public async Task Runs_cancel_stops_a_backup_in_progress_which_ends_Cancelled_without_a_snapshot()
    {
        var gate = GatedFileSystem.ForFileNamed("slow.bin");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        var source = CreateSource("Documents");
        File.WriteAllBytes(Path.Combine(source, "slow.bin"), TestData.Random(100_000, 1));
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);

        var backup = service.Cli().RunAsync("backup", source, "--repo", "laptop");
        await gate.Reached.WaitAsync(Ct);
        var run = Assert.Single((await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs);
        var cancel = await service.Cli().RunAsync("runs", "cancel", run.Id[..8]);
        var result = await backup;

        Assert.Equal(RunStatus.Running, run.Status);
        Assert.Equal(ExitCode.Success, cancel.ExitCode);
        Assert.Contains($"Cancelling run {run.Id[..8]}", cancel.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Cancelled, result.ExitCode);
        Assert.Contains("error: Cancelled.", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("saved", result.Output, StringComparison.Ordinal);
        Assert.Equal(RunStatus.Cancelled, (await GetRunAsync(service, run.Id)).Run.Status);
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        Assert.Empty(await repository.ListSnapshotsAsync(cancellationToken: Ct));

        var again = await service.Cli().RunAsync("runs", "cancel", run.Id);
        Assert.Equal(ExitCode.Failure, again.ExitCode);
        Assert.Contains("is not in progress; it ended cancelled", again.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ctrl_C_in_the_CLI_cancels_the_run_in_the_service()
    {
        var gate = GatedFileSystem.ForFileNamed("slow.bin");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        var source = CreateSource("Documents");
        File.WriteAllBytes(Path.Combine(source, "slow.bin"), TestData.Random(100_000, 1));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        using var ctrlC = new CancellationTokenSource();

        var backup = service.Cli().WithInterrupt(ctrlC.Token).RunAsync("backup", source, "--repo", "laptop");
        await gate.Reached.WaitAsync(Ct);
        await ctrlC.CancelAsync();
        var result = await backup;

        Assert.Equal(ExitCode.Cancelled, result.ExitCode);
        Assert.Contains("error: Cancelled.", result.Error, StringComparison.Ordinal);
        var run = Assert.Single((await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs);
        Assert.Equal(RunStatus.Cancelled, run.Status);
    }

    [Fact]
    public async Task A_run_cut_off_by_a_service_restart_is_Interrupted_and_the_next_backup_reuses_the_packs_it_stored()
    {
        var gate = GatedFileSystem.ForFileNamed("zz-last.bin");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        var source = _temp.Combine("Data");
        Directory.CreateDirectory(source);
        const int Files = 40;
        const int FileSize = 64 * 1024;
        for (var i = 0; i < Files - 1; i++)
        {
            File.WriteAllBytes(Path.Combine(source, $"f{i:00}.bin"), TestData.Random(FileSize, i));
        }

        File.WriteAllBytes(Path.Combine(source, "zz-last.bin"), TestData.Random(FileSize, 99));
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password, smallPacks: true);

        using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        var runId = (await NextAsync(call.ResponseStream)).Started.Id;
        await gate.Reached.WaitAsync(Ct);
        await WaitUntilAsync(() => IndexFiles(path) >= 3);

        await service.RestartAsync();
        gate.Release();

        var interrupted = (await GetRunAsync(service, runId)).Run;
        Assert.Equal(RunStatus.Interrupted, interrupted.Status);
        Assert.Contains("The service stopped while the run was in progress", interrupted.Error, StringComparison.Ordinal);

        var resumed = await service.Cli().RunAsync("backup", source, "--repo", "laptop");
        Assert.Equal(ExitCode.Success, resumed.ExitCode);
        var latest = (await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs[0];
        Assert.Equal(RunStatus.Succeeded, latest.Status);
        Assert.True(
            latest.Summary.BytesAdded < Files * FileSize / 2,
            $"The resumed backup added {latest.Summary.BytesAdded} bytes of {Files * FileSize}; it should reuse what the interrupted run stored.");
    }

    [Fact]
    public async Task A_run_still_running_after_a_crash_is_recorded_as_Interrupted_when_the_service_starts()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.StopAsync();
        var id = Guid.NewGuid();
        await using (var db = StateDatabase.Open(service.DataDirectory))
        {
            db.Runs.Add(new State.RunRecord
            {
                Id = id,
                Kind = State.RunKindValue.Backup,
                Status = State.RunStatusValue.Running,
                Trigger = "manual",
                OwnerSid = CurrentSid,
                RepositoryName = "laptop",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            });
            await db.SaveChangesAsync(Ct);
        }

        await service.RestartAsync();

        var run = (await GetRunAsync(service, id.ToString())).Run;
        Assert.Equal(RunStatus.Interrupted, run.Status);
        Assert.NotNull(run.EndedAt);
        Assert.Contains("The service stopped while the run was in progress", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_standard_user_sees_only_their_own_runs_and_is_refused_another_users_run()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var other = await AddRunOfAnotherAccountAsync(service);

        var list = await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct);
        var show = await service.Cli().RunAsync("runs", "show", other.ToString());

        Assert.Empty(list.Runs);
        Assert.Equal(ExitCode.Failure, show.ExitCode);
        Assert.Contains("Permission denied: run", show.Error, StringComparison.Ordinal);
        Assert.Contains("belongs to another account", show.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_administrator_sees_every_accounts_runs()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var other = await AddRunOfAnotherAccountAsync(service);

        var list = await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct);
        var show = await service.Cli().RunAsync("runs", "show", other.ToString());

        Assert.Equal(other.ToString(), Assert.Single(list.Runs).Id);
        Assert.Equal(ExitCode.Success, show.ExitCode);
    }

    [Fact]
    public async Task Backup_requests_with_relative_sources_are_refused()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { "Documents" } }, cancellationToken: Ct);
        var refused = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(Ct));

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
    }

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta");
        return source;
    }

    private static async Task<Guid> AddRunOfAnotherAccountAsync(ServiceTestHost service)
    {
        var id = Guid.NewGuid();
        await using var db = StateDatabase.Open(service.DataDirectory);
        db.Runs.Add(new State.RunRecord
        {
            Id = id,
            Kind = State.RunKindValue.Backup,
            Status = State.RunStatusValue.Succeeded,
            Trigger = "manual",
            OwnerSid = "S-1-5-21-1111111111-2222222222-3333333333-1001",
            RepositoryName = "theirs",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            EndedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private static Task<GetRunReply> GetRunAsync(ServiceTestHost service, string id) =>
        service.RunsClient().GetAsync(new GetRunRequest { RunId = id }, cancellationToken: Ct).ResponseAsync;

    private static int IndexFiles(string repository) =>
        Directory.Exists(Path.Combine(repository, "index"))
            ? Directory.GetFiles(Path.Combine(repository, "index")).Count(file => !Path.GetFileName(file).Contains('.', StringComparison.Ordinal))
            : 0;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(20, timeout.Token);
        }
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
