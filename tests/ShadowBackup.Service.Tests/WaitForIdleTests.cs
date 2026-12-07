using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The wait-for-idle Condition (ADR 0020), driven by fake tray apps reporting idle times over the real pipe and a fake
/// clock: a scheduled run waits until every reporting session of the plan's owner has been idle long enough, starts
/// anyway after the plan's longest wait, and starts at once with a warning when no session reports.
/// </summary>
public sealed class WaitForIdleTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");

    // Monday 1 June 2026, 10:00 UTC (12:00 in Berlin).
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task A_due_run_waits_while_the_owner_is_at_the_PC_and_starts_once_they_have_been_idle_long_enough()
    {
        await using var service = await ScheduledService.StartAsync(June1, Berlin);
        await CreatePlanAsync(service, "Docs", "--every", "30m", "--wait-for-idle");
        await using var tray = service.IdleReporter(sessionId: 1);

        await service.AdvanceAsync(TimeSpan.FromMinutes(29));
        await service.ReportIdleAsync(tray, TimeSpan.Zero);
        await service.AdvanceAsync(TimeSpan.FromMinutes(6));
        await service.ReportIdleAsync(tray, TimeSpan.FromSeconds(30));
        var waiting = await GetPlanAsync(service, "Docs");
        var notYet = await service.RunsAsync();
        await service.AdvanceAsync(TimeSpan.FromMinutes(10));
        var runs = await service.WaitForEndedRunsAsync(1);

        Assert.Empty(notYet);
        Assert.True(waiting.WaitingForConditions);
        Assert.Equal(PlanWaitingReason.Idle, waiting.WaitingReason);
        var run = Assert.Single(runs);
        Assert.Equal(June1.AddMinutes(44.5), run.StartedAt.ToDateTimeOffset());
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal("schedule", run.Trigger);
        Assert.Equal(string.Empty, run.TriggerDetails);
        Assert.False((await GetPlanAsync(service, "Docs")).WaitingForConditions);
    }

    [Fact]
    public async Task A_run_that_waited_for_idle_as_long_as_its_plan_allows_starts_anyway_and_history_says_why()
    {
        await using var service = await ScheduledService.StartAsync(June1, Berlin);
        await CreatePlanAsync(service, "Docs", "--every", "1h", "--wait-for-idle", "--idle-for", "15m", "--idle-max-wait", "90m");
        await using var tray = service.IdleReporter(sessionId: 1);

        // The owner works without a 15-minute break: a report every 10 minutes says they just used the PC.
        for (var minutes = 0; minutes < 150; minutes += 10)
        {
            await service.ReportIdleAsync(tray, TimeSpan.Zero);
            await service.AdvanceAsync(TimeSpan.FromMinutes(10));
        }

        var runs = await service.WaitForEndedRunsAsync(1);

        var run = Assert.Single(runs);
        Assert.Equal(June1.AddMinutes(150), run.StartedAt.ToDateTimeOffset());
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(0u, run.WarningCount);
        Assert.Equal("schedule", run.Trigger);
        Assert.Contains("waited 1 h 30 min", run.TriggerDetails, StringComparison.Ordinal);
        Assert.Equal(ServiceMessageCodes.WaitedForIdleLongest, run.TriggerDetailsCode);
        Assert.Equal(["90"], run.TriggerDetailsArgs);
        var conditions = (await GetPlanAsync(service, "Docs")).Definition.Conditions;
        Assert.Equal((true, 15u, 90u), (conditions.WaitForIdle, conditions.IdleMinutes, conditions.IdleMaxWaitMinutes));
    }

    [Fact]
    public async Task With_no_tray_app_reporting_for_the_owner_a_due_run_starts_at_once_with_a_warning()
    {
        await using var service = await ScheduledService.StartAsync(June1, Berlin);
        await CreatePlanAsync(service, "Docs", "--every", "30m", "--wait-for-idle");
        await using (var gone = service.IdleReporter(sessionId: 1))
        {
            await service.ReportIdleAsync(gone, TimeSpan.Zero);
            await service.CloseReporterAsync(gone);
        }

        await service.AdvanceAsync(TimeSpan.FromMinutes(30));
        var runs = await service.WaitForEndedRunsAsync(1);
        var warnings = await service.Host.RunsClient().GetAsync(new GetRunRequest { RunId = runs[0].Id }, cancellationToken: Ct);

        var run = Assert.Single(runs);
        Assert.Equal(June1.AddMinutes(30), run.StartedAt.ToDateTimeOffset());
        Assert.Equal(RunStatus.CompletedWithWarnings, run.Status);
        Assert.NotEqual(string.Empty, run.SnapshotId);
        Assert.Equal(string.Empty, run.TriggerDetails);
        var warning = Assert.Single(warnings.Warnings);
        Assert.Contains("no tray app reported", warning.Message, StringComparison.Ordinal);

        // The warning says nothing about the files backed up: the plan's retention policy is applied as after a success.
        // The forget starts only after the backup ended, so wait for it rather than read history at once.
        Assert.Contains(await service.WaitForEndedRunsAsync(1, RunKind.Forget), r => r.Trigger == "retention");
    }

    [Fact]
    public async Task With_several_sessions_a_run_waits_until_every_one_is_idle_and_a_closed_session_no_longer_counts()
    {
        await using var service = await ScheduledService.StartAsync(June1, Berlin);
        await CreatePlanAsync(service, "Docs", "--every", "30m", "--wait-for-idle");
        await using var away = service.IdleReporter(sessionId: 1);
        await using var working = service.IdleReporter(sessionId: 2);
        await service.ReportIdleAsync(away, TimeSpan.FromHours(1));
        await service.AdvanceAsync(TimeSpan.FromMinutes(29));
        await service.ReportIdleAsync(working, TimeSpan.Zero);

        await service.AdvanceAsync(TimeSpan.FromMinutes(1));
        await service.ReportIdleAsync(working, TimeSpan.Zero);
        var waiting = await GetPlanAsync(service, "Docs");
        await service.CloseReporterAsync(working);
        var runs = await service.WaitForEndedRunsAsync(1);

        Assert.Equal(PlanWaitingReason.Idle, waiting.WaitingReason);
        var run = Assert.Single(runs);
        Assert.Equal(June1.AddMinutes(30), run.StartedAt.ToDateTimeOffset());
        Assert.Equal(RunStatus.Succeeded, run.Status);
    }

    [Fact]
    public async Task Back_up_now_never_waits_for_idle()
    {
        await using var service = await ScheduledService.StartAsync(June1, Berlin);
        await CreatePlanAsync(service, "Docs", "--every", "30m", "--wait-for-idle");
        await using var tray = service.IdleReporter(sessionId: 1);
        await service.ReportIdleAsync(tray, TimeSpan.Zero);

        var result = await service.Host.Cli().RunAsync("plan", "run", "Docs");
        var runs = await service.WaitForEndedRunsAsync(1);

        Assert.True(result.ExitCode == ExitCode.Success, result.Error);
        var run = Assert.Single(runs);
        Assert.Equal(June1, run.StartedAt.ToDateTimeOffset());
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal("manual", run.Trigger);
    }

    /// <summary>Creates a plan backing up a new folder named after it into "laptop" (registered on first use).</summary>
    private async Task CreatePlanAsync(ScheduledService service, string name, params string[] options)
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
    }

    private static async Task<PlanInfo> GetPlanAsync(ScheduledService service, string plan) =>
        (await service.Host.PlansClient().GetAsync(new GetPlanRequest { Plan = plan }, cancellationToken: Ct)).Plan;
}
