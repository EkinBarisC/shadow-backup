using System.Text.Json;
using System.Text.RegularExpressions;

using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// CLI <c>verify</c>, <c>forget</c>, <c>prune</c>, <c>key passwd</c> and <c>key recovery</c> against a registered
/// repository run in the service as Runs recorded in history, with M1's output and exit codes: the same repository
/// gives the same output through the service as offline.
/// </summary>
public sealed partial class MaintenanceRunTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Verify_runs_in_the_service_with_the_offline_output_and_is_recorded()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = await RepositoryWithSnapshotsAsync(service, count: 1);

        var online = await service.Cli().RunAsync("verify", "--repo", "laptop");
        var offline = await Offline(path).RunAsync("verify");

        Assert.Equal(ExitCode.Success, online.ExitCode);
        Assert.Equal(string.Empty, online.Error);
        Assert.Contains("No problems found.", online.Output, StringComparison.Ordinal);
        Assert.Equal(offline.Output, online.Output);
        var run = Assert.Single(await RunsAsync(service), r => r.GetProperty("kind").GetString() == "verify");
        Assert.Equal("succeeded", run.GetProperty("status").GetString());
        Assert.Equal("laptop", run.GetProperty("repository").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Damage_found_by_verify_in_the_service_is_reported_as_offline_with_exit_code_1()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = await RepositoryWithSnapshotsAsync(service, count: 1);
        DamageLargestPack(path);

        var online = await service.Cli().RunAsync("verify", "--repo", "laptop");
        var offline = await Offline(path).RunAsync("verify");

        Assert.Equal(ExitCode.Failure, online.ExitCode);
        Assert.Contains("affects snapshot", online.Output, StringComparison.Ordinal);
        Assert.Equal(offline.Output, online.Output);
        Assert.Equal(offline.Error, online.Error);
        Assert.Contains("error: Verify found 1 problem.", online.Error, StringComparison.Ordinal);
        var run = Assert.Single(await RunsAsync(service), r => r.GetProperty("kind").GetString() == "verify");
        Assert.Equal("failed", run.GetProperty("status").GetString());
        Assert.Equal("Verify found 1 problem.", run.GetProperty("error").GetString());
        var info = Assert.Single((await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct)).Runs, r => r.Kind == RunKind.Verify);
        Assert.Equal(ServiceMessageCodes.VerifyFoundProblems, info.ErrorCode);
        Assert.Equal(["1"], info.ErrorArgs);
    }

    [Fact]
    public async Task A_standard_user_sees_no_paths_of_snapshots_they_do_not_own_in_a_verify_report()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var offline = Offline(path);
        await offline.RunAsync("backup", CreateSource("Documents")); // made offline: no owner
        DamageLargestPack(path);

        var online = await service.Cli().RunAsync("verify", "--repo", "laptop");

        Assert.Equal(ExitCode.Failure, online.ExitCode);
        Assert.Contains("problem: ", online.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("affects snapshot", online.Output, StringComparison.Ordinal);
        Assert.Contains("affects snapshot", (await offline.RunAsync("verify")).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Forget_runs_in_the_service_with_the_offline_text_and_json_and_removes_snapshots()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = await RepositoryWithSnapshotsAsync(service, count: 3);
        var offline = Offline(path);

        var dryRun = await service.Cli().RunAsync("forget", "--repo", "laptop", "--keep-last", "1", "--dry-run");
        var dryRunJson = await service.Cli().RunAsync("forget", "--repo", "laptop", "--keep-last", "1", "--dry-run", "--json");

        Assert.Equal(ExitCode.Success, dryRun.ExitCode);
        Assert.Equal((await offline.RunAsync("forget", "--keep-last", "1", "--dry-run")).Output, dryRun.Output);
        Assert.Equal((await offline.RunAsync("forget", "--keep-last", "1", "--dry-run", "--json")).Output, dryRunJson.Output);
        Assert.Contains("Dry run: 1 snapshot would be kept, 2 removed.", dryRun.Output, StringComparison.Ordinal);

        var forget = await service.Cli().RunAsync("forget", "--repo", "laptop", "--keep-last", "1");

        Assert.Equal(ExitCode.Success, forget.ExitCode);
        Assert.Contains("1 snapshot kept, 2 removed.", forget.Output, StringComparison.Ordinal);
        Assert.Single(await ListSnapshotsAsync(path));
        Assert.Equal(3, (await RunsAsync(service)).Count(r => r.GetProperty("kind").GetString() == "forget"));
    }

    [Fact]
    public async Task Forget_in_the_service_considers_a_standard_users_own_snapshots_and_an_administrators_all()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = await RepositoryWithSnapshotsAsync(service, count: 1);
        var offline = Offline(path);
        await offline.RunAsync("backup", CreateSource("Documents")); // made offline: no owner
        await offline.RunAsync("backup", CreateSource("Documents"));
        var owned = (await service.Cli().RunAsync("backup", CreateSource("Documents"), "--repo", "laptop")).ExitCode;
        Assert.Equal(ExitCode.Success, owned);

        var result = await service.Cli().RunAsync("forget", "--repo", "laptop", "--keep-last", "1");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        var left = await ListSnapshotsAsync(path);
        if (Elevation.IsElevated)
        {
            // Every snapshot counts: the newest is kept, the rest removed.
            Assert.Contains("1 snapshot kept, 3 removed.", result.Output, StringComparison.Ordinal);
            Assert.Single(left);
        }
        else
        {
            // Only the caller's two: the unowned ones are an administrator's to forget.
            Assert.Contains("1 snapshot kept, 1 removed.", result.Output, StringComparison.Ordinal);
            Assert.Equal(3, left.Count);
            Assert.Equal(2, left.Count(snapshot => snapshot.OwnerSid is null));
        }
    }

    [Fact]
    public async Task Prune_runs_in_the_service_with_the_offline_output_and_is_recorded()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = await RepositoryWithSnapshotsAsync(service, count: 2, changeBetween: true);
        await service.Cli().RunAsync("forget", "--repo", "laptop", "--keep-last", "1");

        var dryRun = await service.Cli().RunAsync("prune", "--repo", "laptop", "--dry-run");

        Assert.Equal(ExitCode.Success, dryRun.ExitCode);
        Assert.Equal((await Offline(path).RunAsync("prune", "--dry-run")).Output, dryRun.Output);

        var prune = await service.Cli().RunAsync("prune", "--repo", "laptop", "--waste-threshold", "0%");

        Assert.Equal(ExitCode.Success, prune.ExitCode);
        Assert.Contains("1 snapshot kept", prune.Output, StringComparison.Ordinal);
        Assert.StartsWith("Freed ", prune.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1], StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, (await Offline(path).RunAsync("verify", "--read-data")).ExitCode);
        var runs = await RunsAsync(service);
        Assert.Equal(2, runs.Count(r => r.GetProperty("kind").GetString() == "prune" && r.GetProperty("status").GetString() == "succeeded"));
    }

    [Fact]
    public async Task A_prune_streams_its_steps_in_order_and_one_with_nothing_to_do_still_ends_cleanly()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await RepositoryWithSnapshotsAsync(service, count: 2, changeBetween: true);
        await service.Cli().RunAsync("forget", "--repo", "laptop", "--keep-last", "1");

        var full = await PruneEventsAsync(service);
        var nothingToDo = await PruneEventsAsync(service);

        Assert.Equal(RunStatus.Succeeded, full[^1].Ended.Status);
        var fullSteps = StepsOf(full);
        Assert.Equal(fullSteps.Order(), fullSteps);
        Assert.Equal(PruneStep.Delete, fullSteps[^1]);
        Assert.Equal(RunStatus.Succeeded, nothingToDo[^1].Ended.Status);
        var idleSteps = StepsOf(nothingToDo);
        Assert.NotEmpty(idleSteps);
        Assert.Equal(idleSteps.Order(), idleSteps);
        Assert.All(idleSteps, step => Assert.True(step is PruneStep.Mark or PruneStep.Plan, $"{step}"));

        static List<PruneStep> StepsOf(List<RunEvent> events) =>
            [.. events.Where(e => e.EventCase == RunEvent.EventOneofCase.PruneProgress).Select(e => e.PruneProgress.Step)];
    }

    [Fact]
    public async Task A_run_that_cannot_open_the_repository_fails_with_its_error_alone_and_is_recorded()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await RepositoryWithSnapshotsAsync(service, count: 1);
        await service.Cli().RunAsync("repo", "forget-key", "laptop");

        var verify = await service.Cli().RunAsync("verify", "--repo", "laptop");
        var prune = await service.Cli().RunAsync("prune", "--repo", "laptop");

        Assert.Equal(ExitCode.Failure, verify.ExitCode);
        Assert.Equal(string.Empty, verify.Output);
        Assert.StartsWith("error: ", verify.Error, StringComparison.Ordinal);
        Assert.Contains("no longer holds the key", verify.Error, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Failure, prune.ExitCode);
        Assert.All(
            (await RunsAsync(service)).Where(r => r.GetProperty("kind").GetString() is "verify" or "prune"),
            run => Assert.Equal("failed", run.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Key_recovery_in_the_service_prints_a_new_key_that_replaces_the_old_one_and_is_recorded()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        var oldKey = await RegisterWithRecoveryKeyAsync(service, path);

        var result = await service.Cli().RunAsync("key", "recovery", "--repo", "laptop");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains("New recovery key generated. The old recovery key no longer opens the repository.", result.Output, StringComparison.Ordinal);
        Assert.Contains("Recovery key (shown only once", result.Output, StringComparison.Ordinal);
        var newKey = RecoveryKeyLine().Match(result.Output).Groups[1].Value;
        using (await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromRecoveryKey(newKey), Ct))
        {
        }

        await Assert.ThrowsAsync<RepositoryException>(() => Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromRecoveryKey(oldKey), Ct));
        var run = Assert.Single(await RunsAsync(service), r => r.GetProperty("kind").GetString() == "newRecoveryKey");
        Assert.Equal("succeeded", run.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Key_passwd_in_the_service_is_refused_for_a_standard_user()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);

        var result = await service.Cli().WithEnvironment(CliEnvironment.NewPasswordVariable, "new password").RunAsync("key", "passwd", "--repo", "laptop");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("requires an administrator", result.Error, StringComparison.Ordinal);
        using var stillOld = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
    }

    [Fact]
    public async Task Key_passwd_by_an_administrator_changes_the_password_and_the_stored_key_keeps_working()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = await RepositoryWithSnapshotsAsync(service, count: 1);

        var result = await service.Cli().WithEnvironment(CliEnvironment.NewPasswordVariable, "new password").RunAsync("key", "passwd", "--repo", "laptop");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains("Password changed. The old password no longer opens the repository.", result.Output, StringComparison.Ordinal);
        using (await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword("new password"), Ct))
        {
        }

        await Assert.ThrowsAsync<RepositoryException>(() => Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct));
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("verify", "--repo", "laptop")).ExitCode);
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("backup", CreateSource("Documents"), "--repo", "laptop")).ExitCode);
        var run = Assert.Single(await RunsAsync(service), r => r.GetProperty("kind").GetString() == "changePassword");
        Assert.Equal("succeeded", run.GetProperty("status").GetString());
    }

    /// <summary>A repository registered as "laptop" with <paramref name="count"/> snapshots the service made (owned by the caller).</summary>
    private async Task<string> RepositoryWithSnapshotsAsync(ServiceTestHost service, int count, bool changeBetween = false)
    {
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var source = CreateSource("Documents");
        for (var i = 0; i < count; i++)
        {
            if (changeBetween)
            {
                await File.WriteAllBytesAsync(Path.Combine(source, $"data{i}.bin"), RandomBytes(100_000, seed: i), Ct);
            }

            var backup = await service.Cli().RunAsync("backup", source, "--repo", "laptop");
            Assert.Equal(ExitCode.Success, backup.ExitCode);
        }

        return path;
    }

    private static async Task<string> RegisterWithRecoveryKeyAsync(ServiceTestHost service, string path)
    {
        string recoveryKey;
        using (var repository = await TestRepository.InitAsync(new LocalFileSystemBackend(path), Password, Ct))
        {
            recoveryKey = repository.InitialRecoveryKey!.ToDisplayString();
        }

        await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = path, Name = "laptop", Password = Password }, cancellationToken: Ct);
        return recoveryKey;
    }

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "big.bin"), RandomBytes(200_000, seed: 18));
        return source;
    }

    private static CliRunner Offline(string path) =>
        new CliRunner().WithEnvironment(CliEnvironment.RepositoryVariable, path).WithPassword(Password);

    private static void DamageLargestPack(string path)
    {
        var pack = Directory.GetFiles(Path.Combine(path, "data"), "*", SearchOption.AllDirectories).MaxBy(file => new FileInfo(file).Length)!;
        var bytes = File.ReadAllBytes(pack);
        bytes[bytes.Length / 2] ^= 0x01; // inside big.bin's data, not the small security descriptor blob before it
        File.WriteAllBytes(pack, bytes);
    }

    private static async Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string path)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        return await repository.ListSnapshotsAsync(cancellationToken: Ct);
    }

    private static async Task<List<RunEvent>> PruneEventsAsync(ServiceTestHost service)
    {
        using var call = service.RunsClient().Prune(new StartPruneRequest { Repository = "laptop", WasteThreshold = 0 }, cancellationToken: Ct);
        var events = new List<RunEvent>();
        while (await call.ResponseStream.MoveNext(Ct))
        {
            events.Add(call.ResponseStream.Current);
        }

        return events;
    }

    private static async Task<List<JsonElement>> RunsAsync(ServiceTestHost service)
    {
        var runs = await service.Cli().RunAsync("runs", "--json");
        Assert.Equal(ExitCode.Success, runs.ExitCode);
        return [.. JsonDocument.Parse(runs.Output).RootElement.EnumerateArray()];
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    [GeneratedRegex(@"^\s{4}(\S+)\s*$", RegexOptions.Multiline)]
    private static partial Regex RecoveryKeyLine();
}
