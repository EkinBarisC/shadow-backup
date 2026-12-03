using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Contracts;
using ShadowBackup.FileSystem;
using ShadowBackup.Service.Runs;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The service runs plans on their triggers (ADR 0015), driven by a fake clock and fake system events: trigger times
/// across daylight saving and clock changes, catch-up after boot and resume, coalescing, concurrency, conditions,
/// priority, and the next run time clients see.
/// </summary>
public sealed class SchedulerTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    // Berlin: CET (+1) in winter, CEST (+2) from 29 March 2026 02:00 to 25 October 2026 03:00.
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");

    // Monday 1 June 2026, 10:00 UTC (12:00 in Berlin).
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task An_interval_trigger_runs_the_plan_every_interval_at_background_priority_as_scheduled()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Docs", "--every", "30m");

        await service.AdvanceAsync(TimeSpan.FromMinutes(29));
        var early = await service.RunsAsync();
        await service.AdvanceAsync(TimeSpan.FromMinutes(1));
        await service.WaitForEndedRunsAsync(1);
        await service.AdvanceAsync(TimeSpan.FromMinutes(30));
        var runs = await service.WaitForEndedRunsAsync(2);

        Assert.Empty(early);
        Assert.Equal([June1.AddMinutes(30), June1.AddMinutes(60)], runs.Select(r => r.StartedAt.ToDateTimeOffset()));
        Assert.All(runs, run =>
        {
            Assert.Equal(RunStatus.Succeeded, run.Status);
            Assert.Equal("schedule", run.Trigger);
            Assert.Equal("Docs", run.PlanName);
        });
    }

    [Fact]
    public async Task A_daily_trigger_runs_once_a_day_at_its_local_time_across_daylight_saving_changes()
    {
        await using var service = await StartAsync(new DateTimeOffset(2026, 3, 27, 12, 0, 0, TimeSpan.Zero));
        await CreatePlanAsync(service, "Docs", "--daily", "02:30");

        await service.AdvanceAsync(TimeSpan.FromDays(4));
        var spring = await service.WaitForEndedRunsAsync(4);

        Assert.Equal(
            [
                Utc(2026, 3, 28, 1, 30), // 02:30 CET
                Utc(2026, 3, 29, 1, 30), // 02:30 does not exist that night: 03:30 CEST
                Utc(2026, 3, 30, 0, 30), // 02:30 CEST
                Utc(2026, 3, 31, 0, 30),
            ],
            spring.Select(r => r.StartedAt.ToDateTimeOffset()));
    }

    [Fact]
    public async Task A_daily_trigger_runs_once_on_the_night_02_30_happens_twice()
    {
        await using var service = await StartAsync(new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero));
        await CreatePlanAsync(service, "Docs", "--daily", "02:30");

        await service.AdvanceAsync(TimeSpan.FromDays(2));
        var autumn = await service.WaitForEndedRunsAsync(2);

        Assert.Equal([Utc(2026, 10, 25, 0, 30), Utc(2026, 10, 26, 1, 30)], autumn.Select(r => r.StartedAt.ToDateTimeOffset()));
    }

    [Fact]
    public async Task A_weekly_trigger_runs_on_its_days_at_its_local_time()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Docs", "--weekly", "tue,sat@08:15");

        await service.AdvanceAsync(TimeSpan.FromDays(7));
        var runs = await service.WaitForEndedRunsAsync(2);

        // Tuesday 2 June and Saturday 6 June, 08:15 CEST.
        Assert.Equal([Utc(2026, 6, 2, 6, 15), Utc(2026, 6, 6, 6, 15)], runs.Select(r => r.StartedAt.ToDateTimeOffset()));
    }

    [Fact]
    public async Task After_the_clock_is_set_back_a_daily_plan_runs_at_its_next_local_time_by_the_new_clock()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Docs", "--daily", "21:30");
        await service.AdvanceAsync(TimeSpan.FromHours(10));
        await service.WaitForEndedRunsAsync(1);

        // 1 June 20:00 UTC: the clock is set back three days, to 29 May 20:00 UTC (22:00 local, past 21:30).
        service.Clock.SetClock(Utc(2026, 5, 29, 20, 0));
        await service.AdvanceAsync(TimeSpan.FromDays(1));
        var runs = await service.WaitForEndedRunsAsync(2);

        // History is ordered by start time, which the clock change put out of order: 30 May came second.
        Assert.Equal([Utc(2026, 5, 30, 19, 30), Utc(2026, 6, 1, 19, 30)], runs.Select(r => r.StartedAt.ToDateTimeOffset()));
    }

    [Fact]
    public async Task After_the_clock_is_set_forward_a_plan_runs_once_not_once_per_skipped_slot()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Docs", "--every", "1h");

        service.Clock.SetClock(June1.AddDays(2));
        await service.AdvanceAsync(PlanSchedulerMaxSleep);
        await service.WaitForEndedRunsAsync(1);
        await service.AdvanceAsync(TimeSpan.FromMinutes(30));

        Assert.Single(await service.RunsAsync());
    }

    [Fact]
    public async Task After_a_reboot_an_overdue_plan_catches_up_with_exactly_one_run()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Daily", "--daily", "21:30");
        await CreatePlanAsync(service, "Hourly", "--every", "1h");
        await CreatePlanAsync(service, "Weekly", "--weekly", "sun@09:00");

        await service.RebootAsync(offFor: TimeSpan.FromDays(3));
        var runs = await service.WaitForEndedRunsAsync(2);
        await service.AdvanceAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(["Daily", "Hourly"], (await service.RunsAsync()).Select(r => r.PlanName).Order());
        Assert.All(runs, run => Assert.Equal("catch-up", run.Trigger));
        Assert.All(runs, run => Assert.Equal(June1.AddDays(3), run.StartedAt.ToDateTimeOffset()));
        var hourly = await GetPlanAsync(service, "Hourly");
        Assert.Equal(June1.AddDays(3).AddHours(1), hourly.NextRunAt.ToDateTimeOffset());
    }

    [Fact]
    public async Task After_waking_from_sleep_an_overdue_plan_catches_up_with_exactly_one_run()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Docs", "--every", "2h");

        await service.SleepAsync(TimeSpan.FromDays(2));
        var runs = await service.WaitForEndedRunsAsync(1);
        await service.AdvanceAsync(TimeSpan.FromMinutes(119));

        var run = Assert.Single(await service.RunsAsync());
        Assert.Equal("catch-up", run.Trigger);
        Assert.Equal(June1.AddDays(2), run.StartedAt.ToDateTimeOffset());
        Assert.Equal(June1.AddDays(2).AddHours(2), (await GetPlanAsync(service, "Docs")).NextRunAt.ToDateTimeOffset());
    }

    [Fact]
    public async Task Triggers_during_a_run_coalesce_into_one_follow_up_run()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await StartAsync(June1, ReadThrough(gate));
        var source = await CreatePlanAsync(service, "Docs", "--every", "30m");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");

        await service.AdvanceAsync(TimeSpan.FromMinutes(30));
        await gate.Reached;
        await service.AdvanceWhileRunningAsync(TimeSpan.FromMinutes(30));
        await service.AdvanceWhileRunningAsync(TimeSpan.FromMinutes(30));
        var whileRunning = await service.RunsAsync();
        gate.Release();
        var runs = await service.WaitForEndedRunsAsync(2);
        await Task.Delay(200, Ct);

        Assert.Single(whileRunning);
        Assert.Equal(2, (await service.RunsAsync()).Count);
        Assert.All(runs, run => Assert.Equal(RunStatus.Succeeded, run.Status));
        Assert.All(runs, run => Assert.Equal("schedule", run.Trigger));
        Assert.Equal(June1.AddMinutes(30), runs[0].StartedAt.ToDateTimeOffset());
        Assert.Equal(June1.AddMinutes(90), runs[1].StartedAt.ToDateTimeOffset());
    }

    [Fact]
    public async Task Plan_run_while_the_plan_runs_waits_for_and_follows_its_one_follow_up_run()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await StartAsync(June1, ReadThrough(gate));
        var source = await CreatePlanAsync(service, "Docs");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        var first = service.Host.Cli().RunAsync("plan", "run", "Docs");
        await gate.Reached;

        var second = service.Host.Cli().RunAsync("plan", "run", "Docs");
        var third = service.Host.Cli().RunAsync("plan", "run", "Docs");
        var runner = service.Host.Services.GetRequiredService<PlanRunner>();
        var plan = Guid.Parse((await GetPlanAsync(service, "Docs")).Id);
        await WaitUntilAsync(() => Task.FromResult(runner.FollowUpRequests(plan) == 2));
        gate.Release();
        var results = await Task.WhenAll(first, second, third);
        var runs = await service.WaitForEndedRunsAsync(2);

        Assert.All(results, result => Assert.Equal(ExitCode.Success, result.ExitCode));
        Assert.Equal(2, runs.Count);
        Assert.All(runs, run => Assert.Equal("manual", run.Trigger));
        Assert.Equal(results[1].Output, results[2].Output);
        Assert.NotEqual(results[0].Output, results[1].Output);
    }

    [Fact]
    public async Task Runs_of_different_plans_into_the_same_repository_run_at_the_same_time()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await StartAsync(June1, ReadThrough(gate));
        var docs = await CreatePlanAsync(service, "Docs", "--every", "30m");
        var pictures = await CreatePlanAsync(service, "Pictures", "--every", "30m");
        File.WriteAllText(Path.Combine(docs, "held.txt"), "held");
        File.WriteAllText(Path.Combine(pictures, "held.txt"), "held");

        await service.AdvanceAsync(TimeSpan.FromMinutes(30));
        var coordinator = service.Host.Services.GetRequiredService<RunCoordinator>();
        await WaitUntilAsync(() => Task.FromResult(coordinator.Active.Count == 2));
        var running = await service.RunsAsync();
        gate.Release();
        var runs = await service.WaitForEndedRunsAsync(2);

        Assert.Equal(2, running.Count(r => r.Status == RunStatus.Running));
        Assert.Equal(["Docs", "Pictures"], runs.Select(r => r.PlanName).Order());
        Assert.All(runs, run => Assert.Equal(RunStatus.Succeeded, run.Status));
    }

    [Fact]
    public async Task On_battery_a_not_on_battery_plan_records_a_skipped_run_and_runs_when_AC_returns()
    {
        await using var service = await StartAsync(June1);
        await service.ActAsync(() => service.Events.SwitchToBattery(true));
        await CreatePlanAsync(service, "Docs", "--every", "30m", "--not-on-battery");
        await CreatePlanAsync(service, "Anyway", "--every", "30m");

        await service.AdvanceAsync(TimeSpan.FromMinutes(30));
        var skipped = await service.WaitForEndedRunsAsync(2);
        await service.AdvanceAsync(TimeSpan.FromMinutes(45));
        var stillOnBattery = await service.WaitForEndedRunsAsync(3);
        var waiting = await service.Host.Cli().RunAsync("plan", "show", "Docs");
        await service.ActAsync(() => service.Events.SwitchToBattery(false));
        var runs = await service.WaitForEndedRunsAsync(4);

        var docs = skipped.Single(r => r.PlanName == "Docs");
        Assert.Equal(RunStatus.Skipped, docs.Status);
        Assert.Contains("on battery", docs.Error, StringComparison.Ordinal);
        Assert.Equal(ServiceMessageCodes.PlanOnBattery, docs.ErrorCode);
        Assert.Equal(RunStatus.Succeeded, skipped.Single(r => r.PlanName == "Anyway").Status);
        Assert.Single(stillOnBattery, r => r.PlanName == "Docs");
        Assert.Contains("Next run:    waiting for its conditions (AC power)", waiting.Output, StringComparison.Ordinal);
        var resumed = runs.Where(r => r.PlanName == "Docs").ToList();
        Assert.Equal([RunStatus.Skipped, RunStatus.Succeeded], resumed.Select(r => r.Status));
        Assert.Equal(June1.AddMinutes(75), resumed[1].StartedAt.ToDateTimeOffset());
        Assert.False((await GetPlanAsync(service, "Docs")).WaitingForConditions);
    }

    [Fact]
    public async Task A_plan_waiting_for_AC_power_says_so_and_its_waiting_state_changes_arrive_on_the_feed()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Docs", "--every", "30m", "--not-on-battery");
        using var feed = EventFeed.Watch(service.Host.CreateChannel());
        await feed.NextAsync();

        await service.ActAsync(() => service.Events.SwitchToBattery(true));
        await service.AdvanceAsync(TimeSpan.FromMinutes(30));
        var waiting = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.PlanWaitingChanged)).PlanWaitingChanged;
        var plan = await GetPlanAsync(service, "Docs");
        await service.ActAsync(() => service.Events.SwitchToBattery(false));
        var cleared = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.PlanWaitingChanged)).PlanWaitingChanged;
        // The pass starts the run before it tells the plan's waiting state changed, so the start may come first.
        var started = feed.Received.FirstOrDefault(e => e.EventCase == ServiceEvent.EventOneofCase.RunStarted)?.RunStarted
            ?? (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.RunStarted)).RunStarted;

        Assert.True(waiting.WaitingForConditions);
        Assert.Equal(PlanWaitingReason.Battery, waiting.WaitingReason);
        Assert.Equal(PlanWaitingReason.Battery, plan.WaitingReason);
        Assert.Contains(feed.Received, e => e.RunEnded is { Status: RunStatus.Skipped, PlanName: "Docs" });
        Assert.False(cleared.WaitingForConditions);
        Assert.Equal(PlanWaitingReason.None, cleared.WaitingReason);
        Assert.Equal("Docs", started.PlanName);
    }

    [Fact]
    public async Task A_scheduled_run_waits_while_the_repositorys_disk_is_not_connected_and_runs_when_it_is()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Docs", "--every", "30m");
        var destination = await SetRepositoryVolumeAsync(service, Guid.NewGuid());

        await service.AdvanceAsync(TimeSpan.FromMinutes(30));
        var skipped = Assert.Single(await service.WaitForEndedRunsAsync(1));
        var waiting = await GetPlanAsync(service, "Docs");
        var show = await service.Host.Cli().RunAsync("plan", "show", "Docs");
        await SetRepositoryVolumeAsync(service, destination);
        await service.ActAsync(() => service.Events.ConnectVolume(destination));
        var runs = await service.WaitForEndedRunsAsync(2);

        Assert.Equal(RunStatus.Skipped, skipped.Status);
        Assert.Contains("is not connected", skipped.Error, StringComparison.Ordinal);
        Assert.Equal((ServiceMessageCodes.DriveNotConnected, 1), (skipped.ErrorCode, skipped.ErrorArgs.Count));
        Assert.True(waiting.WaitingForConditions);
        Assert.Equal(PlanWaitingReason.DriveNotConnected, waiting.WaitingReason);
        Assert.Contains("Next run:    waiting for its repository's disk to be connected", show.Output, StringComparison.Ordinal);
        // Both start at the same (fake) instant, so the order between them is not known.
        Assert.Equal(RunStatus.Succeeded, runs.Single(r => r.Id != skipped.Id).Status);
        Assert.False((await GetPlanAsync(service, "Docs")).WaitingForConditions);
    }

    /// <summary>Records <paramref name="volume"/> as the volume of the repository's disk; returns the one recorded before.</summary>
    private static async Task<Guid> SetRepositoryVolumeAsync(ScheduledService service, Guid volume)
    {
        await using var db = StateDatabase.Open(service.Host.DataDirectory);
        var registration = db.Repositories.Single();
        var before = registration.VolumeId!.Value;
        registration.VolumeId = volume;
        await db.SaveChangesAsync(Ct);
        return before;
    }

    [Fact]
    public async Task The_metered_connection_condition_does_not_hold_back_a_local_destination()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Docs", "--every", "30m", "--not-on-metered-connection");

        await service.AdvanceAsync(TimeSpan.FromMinutes(30));
        var run = Assert.Single(await service.WaitForEndedRunsAsync(1));

        Assert.Equal(RunStatus.Succeeded, run.Status);
    }

    [Fact]
    public async Task Scheduled_runs_read_at_background_priority_and_manual_runs_at_normal_priority()
    {
        var probe = new PriorityProbeFileSystem();
        await using var service = await StartAsync(June1, ReadThrough(probe));
        await CreatePlanAsync(service, "Docs", "--every", "30m");

        await service.AdvanceAsync(TimeSpan.FromMinutes(30));
        await service.WaitForEndedRunsAsync(1);
        var scheduled = probe.TakeReads();

        // A new file, so the manual run reads content too (unchanged files are reused from the parent snapshot).
        File.WriteAllText(Path.Combine(_temp.Combine("Docs"), "new.txt"), "new");
        var manual = await service.Host.Cli().RunAsync("plan", "run", "Docs");
        var manualReads = probe.TakeReads();

        Assert.Equal(ExitCode.Success, manual.ExitCode);
        Assert.NotEmpty(scheduled);
        Assert.All(scheduled, inBackground => Assert.True(inBackground));
        Assert.NotEmpty(manualReads);
        Assert.All(manualReads, inBackground => Assert.False(inBackground));
    }

    [Fact]
    public async Task A_paused_plan_does_not_run_and_counts_from_its_resume()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Docs", "--every", "1h");

        await service.CliActAsync("plan", "pause", "Docs");
        var paused = await GetPlanAsync(service, "Docs");
        await service.AdvanceAsync(TimeSpan.FromHours(5));
        await service.CliActAsync("plan", "resume", "Docs");
        var resumed = await GetPlanAsync(service, "Docs");
        await service.AdvanceAsync(TimeSpan.FromMinutes(59));

        Assert.Null(paused.NextRunAt);
        Assert.Empty(await service.RunsAsync());
        Assert.Equal(June1.AddHours(6), resumed.NextRunAt.ToDateTimeOffset());
    }

    [Fact]
    public async Task Plan_list_and_plan_show_give_each_plans_next_run_time()
    {
        await using var service = await StartAsync(June1);
        await CreatePlanAsync(service, "Docs", "--daily", "21:30");
        await CreatePlanAsync(service, "Manual");

        var table = await service.Host.Cli().RunAsync("plan", "list");
        var show = await service.Host.Cli().RunAsync("plan", "show", "Docs");
        var json = JsonDocument.Parse((await service.Host.Cli().RunAsync("plan", "show", "Docs", "--json")).Output).RootElement;
        var manualJson = JsonDocument.Parse((await service.Host.Cli().RunAsync("plan", "show", "Manual", "--json")).Output).RootElement;

        // The CLI shows times in the local time zone of the PC it runs on.
        var next = Utc(2026, 6, 1, 19, 30);
        var local = next.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Matches(@"(?m)^Name +ID +Repository +Status +Next run +Last success +Sources\r?$", table.Output);
        Assert.Matches($@"(?m)^Docs +[0-9a-f]{{8}} +laptop +active +{local} +", table.Output);
        Assert.Matches(@"(?m)^Manual +[0-9a-f]{8} +laptop +active +- +", table.Output);
        Assert.Contains($"Next run:    {local}", show.Output, StringComparison.Ordinal);
        Assert.Equal(next, json.GetProperty("nextRunAt").GetDateTimeOffset());
        Assert.False(json.GetProperty("waitingForConditions").GetBoolean());
        Assert.Equal(JsonValueKind.Null, manualJson.GetProperty("nextRunAt").ValueKind);
    }

    private static TimeSpan PlanSchedulerMaxSleep => Scheduling.PlanScheduler.MaxSleep;

    private static async Task<ScheduledService> StartAsync(DateTimeOffset start, Action<IServiceCollection>? configure = null) =>
        await ScheduledService.StartAsync(start, Berlin, configure);

    /// <summary>Creates a plan backing up a new folder named after it into "laptop" (registered on first use); returns the folder.</summary>
    private async Task<string> CreatePlanAsync(ScheduledService service, string name, params string[] options)
    {
        var repository = _temp.Combine("repo");
        if (!Directory.Exists(repository))
        {
            await service.Host.RegisterRepositoryAsync(repository, "laptop", Password);
        }

        var source = _temp.Combine(name);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), name);
        await service.CliActAsync(["plan", "create", name, source, "--repo", "laptop", .. options]);
        return source;
    }

    private static async Task<PlanInfo> GetPlanAsync(ScheduledService service, string plan) =>
        (await service.Host.PlansClient().GetAsync(new GetPlanRequest { Plan = plan }, cancellationToken: Ct)).Plan;

    private static Action<IServiceCollection> ReadThrough(IFileSystemMetadata fileSystem) => services =>
    {
        services.RemoveAll<IFileSystemMetadata>();
        services.AddSingleton(fileSystem);
    };

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute) => new(year, month, day, hour, minute, 0, TimeSpan.Zero);
}
