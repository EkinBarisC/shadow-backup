using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// Retention and repository upkeep without the user (ADR 0015): the plan's retention policy is applied by a Forget run
/// after each successful backup of the plan, and each repository's maintenance schedule starts prune and verify runs on
/// the scheduler, with its conditions. All of them are recorded in run history with their summary.
/// </summary>
public sealed class RetentionAndMaintenanceTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");

    // Monday 1 June 2026, 10:00 UTC.
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private static readonly string[] KeepOnlyTheLast =
        ["--keep-last", "1", "--keep-hourly", "0", "--keep-daily", "0", "--keep-weekly", "0", "--keep-monthly", "0", "--keep-yearly", "0"];

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task After_each_successful_plan_backup_a_forget_applies_its_retention_policy_to_that_plans_snapshots_only()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var documents = CreateSource("Documents");
        var pictures = CreateSource("Pictures");
        await CliAsync(service, ["plan", "create", "Docs", documents, "--repo", "laptop", .. KeepOnlyTheLast]);
        await CliAsync(service, ["plan", "create", "Photos", pictures, "--repo", "laptop", .. KeepOnlyTheLast]);
        await CliAsync(service, "plan", "run", "Photos");
        await CliAsync(service, "backup", documents, "--repo", "laptop"); // no plan: the plan's forget must leave it alone
        await WaitForForgetsAsync(service, "Photos", 1);

        for (var i = 0; i < 3; i++)
        {
            File.WriteAllText(Path.Combine(documents, $"new{i}.txt"), $"change {i}");
            await CliAsync(service, "plan", "run", "Docs");
        }

        var forgets = await WaitForForgetsAsync(service, "Docs", 3);
        var table = await CliAsync(service, "runs");

        var snapshots = await ListSnapshotsAsync(path);
        Assert.Single(snapshots, s => s.Plan?.Name == "Docs");
        Assert.Single(snapshots, s => s.Plan?.Name == "Photos");
        Assert.Single(snapshots, s => s.Plan is null);
        var newestDocs = (await RunsAsync(service)).Where(r => r.Kind == RunKind.Backup && r.PlanName == "Docs").MaxBy(r => r.StartedAt.ToDateTimeOffset())!;
        Assert.Equal(newestDocs.SnapshotId, snapshots.Single(s => s.Plan?.Name == "Docs").Id);
        Assert.All(forgets, forget =>
        {
            Assert.Equal(RunStatus.Succeeded, forget.Status);
            Assert.Equal("retention", forget.Trigger);
            Assert.Equal(1, forget.ForgetSummary.Kept);
        });
        Assert.Equal([0, 1, 1], forgets.Select(f => f.ForgetSummary.Removed));
        Assert.Matches(@"(?m)^[0-9a-f]{8} .+ forget +Succeeded .+ laptop +1 snapshot removed, 1 kept", table.Output);
    }

    [Fact]
    public async Task No_forget_runs_after_a_plan_backup_that_completed_with_warnings()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var documents = CreateSource("Documents");
        await CliAsync(service, ["plan", "create", "Docs", documents, "--repo", "laptop", .. KeepOnlyTheLast]);
        await CliAsync(service, "plan", "run", "Docs");
        await WaitForForgetsAsync(service, "Docs", 1);
        var locked = Path.Combine(documents, "locked.txt");
        File.WriteAllText(locked, "in use");

        CliResult withWarnings;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            withWarnings = await service.Cli().RunAsync("plan", "run", "Docs");
        }

        await WaitUntilIdleAsync(service, "Docs");

        Assert.Equal(ExitCode.CompletedWithWarnings, withWarnings.ExitCode);
        Assert.Equal(2, (await ListSnapshotsAsync(path)).Count(s => s.Plan?.Name == "Docs"));
        var runs = await RunsAsync(service);
        Assert.Equal([RunKind.Backup, RunKind.Forget, RunKind.Backup], runs.Select(r => r.Kind));
        Assert.Equal(RunStatus.CompletedWithWarnings, runs[^1].Status);
    }

    [Fact]
    public async Task No_forget_runs_after_a_plan_backup_that_failed()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var documents = CreateSource("Documents");
        await CliAsync(service, "plan", "create", "Docs", documents, "--repo", "laptop");
        Directory.Delete(documents, recursive: true);

        var failed = await service.Cli().RunAsync("plan", "run", "Docs");
        CreateSource("Documents");
        await CliAsync(service, "plan", "run", "Docs");
        await WaitForForgetsAsync(service, "Docs", 1);

        Assert.Equal(ExitCode.Failure, failed.ExitCode);
        var runs = await RunsAsync(service);
        Assert.Equal([RunKind.Backup, RunKind.Backup, RunKind.Forget], runs.Select(r => r.Kind));
        Assert.Equal(RunStatus.Failed, runs[0].Status);
    }

    [Fact]
    public async Task A_repository_has_the_default_maintenance_schedule_counting_from_its_registration()
    {
        await using var service = await ScheduledService.StartAsync(June1, Berlin);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        var json = JsonDocument.Parse((await CliAsync(service.Host, "repo", "maintenance", "laptop", "--json")).Output).RootElement;
        var text = await CliAsync(service.Host, "repo", "maintenance", "laptop");

        Assert.Equal("laptop", json.GetProperty("repository").GetProperty("name").GetString());
        Assert.Equal(7, json.GetProperty("pruneEveryDays").GetInt32());
        Assert.Equal(7, json.GetProperty("verifyEveryDays").GetInt32());
        Assert.Equal(30, json.GetProperty("dataVerifyEveryDays").GetInt32());
        Assert.Equal(5, json.GetProperty("dataVerifyPercent").GetInt32());
        Assert.True(json.GetProperty("notOnBattery").GetBoolean());
        Assert.Equal(June1.AddDays(7), json.GetProperty("nextPruneAt").GetDateTimeOffset());
        Assert.Equal(June1.AddDays(7), json.GetProperty("nextVerifyAt").GetDateTimeOffset());
        Assert.Equal(June1.AddDays(30), json.GetProperty("nextDataVerifyAt").GetDateTimeOffset());
        Assert.False(json.GetProperty("waitingForConditions").GetBoolean());
        Assert.Matches(@"(?m)^Prune: +every week, next ", text.Output);
        Assert.Matches(@"(?m)^Data verify: +every 30 days, next .+, reads 5% of the packs\r?$", text.Output);
        Assert.Matches(@"(?m)^Conditions: +not on battery\r?$", text.Output);
    }

    [Fact]
    public async Task A_standard_user_may_not_change_a_maintenance_schedule()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        var result = await service.Cli().RunAsync("repo", "maintenance", "laptop", "--prune-every", "1d");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("Changing a repository's maintenance schedule requires an administrator", result.Error, StringComparison.Ordinal);
        var json = JsonDocument.Parse((await CliAsync(service, "repo", "maintenance", "laptop", "--json")).Output).RootElement;
        Assert.Equal(7, json.GetProperty("pruneEveryDays").GetInt32());
    }

    [Fact]
    public async Task An_administrator_changes_a_maintenance_schedule_and_the_scheduler_follows_it()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ScheduledService.StartAsync(June1, Berlin);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        var changed = await service.CliActAsync(
            "repo", "maintenance", "laptop", "--prune-every", "1d", "--verify-every", "never", "--data-verify-every", "2w", "--data-verify-percent", "20",
            "--not-on-battery", "false", "--json");
        await service.AdvanceAsync(TimeSpan.FromDays(1));
        var prune = Assert.Single(await service.WaitForEndedRunsAsync(1, RunKind.Prune));

        var json = JsonDocument.Parse(changed.Output).RootElement;
        Assert.Equal(1, json.GetProperty("pruneEveryDays").GetInt32());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("verifyEveryDays").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("nextVerifyAt").ValueKind);
        Assert.Equal(14, json.GetProperty("dataVerifyEveryDays").GetInt32());
        Assert.Equal(20, json.GetProperty("dataVerifyPercent").GetInt32());
        Assert.False(json.GetProperty("notOnBattery").GetBoolean());
        Assert.Equal(June1.AddDays(1), prune.StartedAt.ToDateTimeOffset());
        Assert.DoesNotContain(await service.AllRunsAsync(), r => r.Kind == RunKind.Verify);
    }

    [Fact]
    public async Task Prune_and_verify_run_weekly_and_a_data_verify_monthly_as_maintenance_runs_recorded_with_their_summary()
    {
        await using var service = await ScheduledService.StartAsync(June1, Berlin);
        await RepositoryWithUnusedDataAsync(service.Host);

        await service.AdvanceAsync(TimeSpan.FromDays(7));
        var weeklyPrune = Assert.Single(await service.WaitForEndedRunsAsync(1, RunKind.Prune));
        var weeklyVerify = Assert.Single(await service.WaitForEndedRunsAsync(1, RunKind.Verify));
        var table = await CliAsync(service.Host, "runs");
        var json = JsonDocument.Parse((await CliAsync(service.Host, "runs", "--json")).Output).RootElement.EnumerateArray().ToList();

        // Away for the rest of the month: the PC sleeps until after the data verify came due.
        await service.SleepAsync(TimeSpan.FromDays(24));
        var verifies = await service.WaitForEndedRunsAsync(2, RunKind.Verify);
        await service.WaitForEndedRunsAsync(2, RunKind.Prune);

        foreach (var run in new[] { weeklyPrune, weeklyVerify })
        {
            Assert.Equal(RunStatus.Succeeded, run.Status);
            Assert.Equal("schedule", run.Trigger);
            Assert.Equal(June1.AddDays(7), run.StartedAt.ToDateTimeOffset());
            Assert.Equal("laptop", run.RepositoryName);
            Assert.Equal(CurrentSid, run.OwnerSid);
        }

        Assert.True(weeklyPrune.PruneSummary.BytesFreed > 0);
        Assert.True(weeklyPrune.PruneSummary.PacksDeleted + weeklyPrune.PruneSummary.PacksRepacked > 0);
        Assert.Equal(0, weeklyVerify.VerifySummary.Problems);
        Assert.True(weeklyVerify.VerifySummary.Packs > 0);
        Assert.Equal(0, weeklyVerify.VerifySummary.PacksDataRead);
        Assert.Matches(@"(?m) prune +Succeeded .+ laptop +freed .+, \d+ packs deleted, \d+ repacked", table.Output);
        Assert.Matches(@"(?m) verify +Succeeded .+ laptop +checked \d+ packs, no problems found", table.Output);
        var pruneJson = json.Single(r => r.GetProperty("kind").GetString() == "prune");
        Assert.Equal(weeklyPrune.PruneSummary.BytesFreed, pruneJson.GetProperty("pruneSummary").GetProperty("bytesFreed").GetInt64());
        Assert.Equal(JsonValueKind.Null, pruneJson.GetProperty("verifySummary").ValueKind);

        // The month's data verify replaces the structural one due with it; it reads its sample of the packs.
        var dataVerify = verifies[1];
        Assert.Equal(RunStatus.Succeeded, dataVerify.Status);
        Assert.Equal("catch-up", dataVerify.Trigger);
        Assert.True(dataVerify.VerifySummary.PacksDataRead > 0);
        Assert.Equal(2, (await service.AllRunsAsync()).Count(r => r.Kind == RunKind.Verify));
    }

    [Fact]
    public async Task On_battery_maintenance_is_recorded_as_skipped_once_and_runs_when_AC_power_returns()
    {
        await using var service = await ScheduledService.StartAsync(June1, Berlin);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await service.ActAsync(() => service.Events.SwitchToBattery(true));

        await service.AdvanceAsync(TimeSpan.FromDays(7));
        await service.AdvanceAsync(TimeSpan.FromHours(2));
        var onBattery = await service.AllRunsAsync();
        var waiting = JsonDocument.Parse((await CliAsync(service.Host, "repo", "maintenance", "laptop", "--json")).Output).RootElement;
        await service.ActAsync(() => service.Events.SwitchToBattery(false));
        await service.WaitForEndedRunsAsync(2, RunKind.Prune);
        await service.WaitForEndedRunsAsync(2, RunKind.Verify);
        var runs = await service.AllRunsAsync();

        Assert.Equal([RunKind.Prune, RunKind.Verify], onBattery.Select(r => r.Kind).OrderBy(kind => kind.ToString()));
        Assert.All(onBattery, run =>
        {
            Assert.Equal(RunStatus.Skipped, run.Status);
            Assert.Contains("on battery", run.Error, StringComparison.Ordinal);
            Assert.Equal(ServiceMessageCodes.MaintenanceOnBattery, run.ErrorCode);
        });
        Assert.True(waiting.GetProperty("waitingForConditions").GetBoolean());
        Assert.All(runs.Except(onBattery), run =>
        {
            Assert.Equal(RunStatus.Succeeded, run.Status);
            Assert.Equal(June1.AddDays(7).AddHours(2), run.StartedAt.ToDateTimeOffset());
        });
        Assert.Equal(4, runs.Count);
    }

    [Fact]
    public async Task A_verify_that_finds_damage_writes_a_critical_event()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        await CliAsync(service, "backup", CreateSource("Documents"), "--repo", "laptop");
        var pack = Directory.GetFiles(Path.Combine(path, "data"), "*", SearchOption.AllDirectories).MaxBy(file => new FileInfo(file).Length)!;
        var bytes = File.ReadAllBytes(pack);
        bytes[bytes.Length / 2] ^= 0x01;
        File.WriteAllBytes(pack, bytes);

        var verify = await service.Cli().RunAsync("verify", "--repo", "laptop");

        // Critical events reach the Windows Event Log (ServiceLoggingTests); the service log shows the same event.
        Assert.Equal(ExitCode.Failure, verify.ExitCode);
        var critical = Assert.Single(ServiceLog(service), e => e.TryGetProperty("@l", out var level) && level.GetString() == "Fatal");
        Assert.Equal("laptop", critical.GetProperty("Repository").GetString());
        Assert.Equal(1, critical.GetProperty("Problems").GetInt32());
        var run = (await RunsAsync(service)).Single(r => r.Kind == RunKind.Verify);
        Assert.Equal(1, run.VerifySummary.Problems);
    }

    private static string CurrentSid => System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;

    /// <summary>"laptop" with two snapshots of a changing folder, of which forget removed the first: prune has data to free.</summary>
    private async Task RepositoryWithUnusedDataAsync(ServiceTestHost service)
    {
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var source = CreateSource("Documents");
        await CliAsync(service, "backup", source, "--repo", "laptop");
        File.WriteAllBytes(Path.Combine(source, "big.bin"), RandomBytes(300_000, seed: 2));
        await CliAsync(service, "backup", source, "--repo", "laptop");
        await CliAsync(service, "forget", "--repo", "laptop", "--keep-last", "1");
    }

    private static async Task<CliResult> CliAsync(ServiceTestHost service, params string[] args)
    {
        var result = await service.Cli().RunAsync(args);
        Assert.True(result.ExitCode == ExitCode.Success, result.Error);
        return result;
    }

    /// <summary>Waits until <paramref name="count"/> forget runs of the plan ended; returns them, oldest first.</summary>
    private static async Task<List<RunInfo>> WaitForForgetsAsync(ServiceTestHost service, string plan, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var forgets = (await RunsAsync(service)).Where(r => r.Kind == RunKind.Forget && r.PlanName == plan).ToList();
            if (forgets.Count(r => r.Status != RunStatus.Running) >= count)
            {
                return forgets;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    /// <summary>Waits until the plan has no run in progress, including the forget that may follow its backup.</summary>
    private static async Task WaitUntilIdleAsync(ServiceTestHost service, string plan)
    {
        var plans = await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct);
        var planId = Guid.Parse(plans.Plans.Single(p => p.Definition.Name == plan).Id);
        var runner = service.Services.GetRequiredService<Runs.PlanRunner>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (runner.IsRunning(planId))
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    /// <summary>Every run in history, oldest first.</summary>
    private static async Task<List<RunInfo>> RunsAsync(ServiceTestHost service) =>
        [.. (await service.RunsClient().ListAsync(new ListRunsRequest { Limit = 1000 }, cancellationToken: Ct)).Runs.Reverse()];

    private static async Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string path)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        return await repository.ListSnapshotsAsync(cancellationToken: Ct);
    }

    private static List<JsonElement> ServiceLog(ServiceTestHost service)
    {
        var logFile = Assert.Single(Directory.GetFiles(Path.Combine(service.DataDirectory, "logs"), "service-*.log"));
        using var stream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return [.. reader.ReadToEnd()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonDocument.Parse(line).RootElement)];
    }

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "big.bin"), RandomBytes(200_000, seed: 18));
        return source;
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
