using System.Security.Principal;

using Microsoft.Extensions.DependencyInjection;

using ShadowBackup.App.Services;
using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;
using ShadowBackup.Service.Scheduling;
using ShadowBackup.Service.Tests;

namespace ShadowBackup.App.Tests;

/// <summary>
/// The tray's idle reports (ADR 0020), over the real service and its scheduler on a fake clock, with the session's
/// input faked: they reach the scheduler, which holds a plan waiting for idle while the user works, and Home says so.
/// </summary>
public sealed class IdleReportTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    // Monday 1 June 2026, 10:00 UTC.
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_trays_idle_reports_hold_a_plan_waiting_for_idle_while_the_user_works_and_Home_shows_why()
    {
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = _temp.Combine("Docs");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "Docs");
        await service.CliActAsync("plan", "create", "Docs", source, "--repo", "laptop", "--every", "30m", "--wait-for-idle");
        await service.AdvanceAsync(TimeSpan.FromMinutes(29));
        var clock = new FakeClock(June1, TimeZoneInfo.Utc);
        var input = new FakeSessionInput { SessionId = 7, IdleTime = TimeSpan.Zero };

        // Through the scheduler's pass after the tray's first report, so its timer is set before time moves.
        TestApp? started = null;
        await service.ActAsync(async () =>
        {
            started = await TestApp.StartAsync(service.Host, clock: clock, input: input);
            await UntilServiceHearsAsync(service, idle => idle < TimeSpan.FromMinutes(1));
        });
        await using var app = started!;
        var docs = await PlanAsync(app, "Docs");
        await service.AdvanceAsync(TimeSpan.FromMinutes(1));
        await app.UntilAsync(() => docs.IsWaiting, "Home shows the plan waiting");
        var waiting = await app.OnUi(() => docs.Waiting);
        var whileWorking = await service.RunsAsync();

        input.IdleTime = TimeSpan.FromMinutes(15);
        clock.Advance(IdleReporter.ReportInterval);
        var runs = await service.WaitForEndedRunsAsync(1);
        await app.UntilAsync(() => !docs.IsWaiting, "Home shows the plan no longer waiting");

        Assert.Equal("Waiting until the PC is idle", waiting);
        Assert.Empty(whileWorking);
        var run = Assert.Single(runs);
        Assert.Equal(June1.AddMinutes(30), run.StartedAt.ToDateTimeOffset());
        Assert.Equal(RunStatus.Succeeded, run.Status);
    }

    [Fact]
    public async Task Disposing_the_reporter_closes_its_stream_and_the_session_no_longer_counts()
    {
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service.Host, clock: new FakeClock(June1, TimeZoneInfo.Utc), input: new FakeSessionInput());
        await UntilServiceHearsAsync(service, _ => true);

        await app.OnUi(app.IdleReporter!.Dispose);

        await WaitUntilAsync(() => Reports(service).IdleTimes(CurrentSid).Count == 0, "the service forgets the session");
    }

    private static string CurrentSid => WindowsIdentity.GetCurrent().User!.Value;

    private static IIdleSource Reports(ScheduledService service) => service.Host.Services.GetRequiredService<IIdleSource>();

    /// <summary>Waits until the service has a report from this account's session that <paramref name="matches"/>.</summary>
    private static Task UntilServiceHearsAsync(ScheduledService service, Func<TimeSpan, bool> matches) =>
        WaitUntilAsync(() => Reports(service).IdleTimes(CurrentSid) is [var idle] && matches(idle), "the service has the tray's idle report");

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting until {because}.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<HomePlanItem> PlanAsync(TestApp app, string name)
    {
        await app.UntilAsync(() => app.Home.Plans.Any(p => p.Name == name), $"Home shows plan {name}");
        return await app.OnUi(() => app.Home.Plans.Single(p => p.Name == name));
    }
}
