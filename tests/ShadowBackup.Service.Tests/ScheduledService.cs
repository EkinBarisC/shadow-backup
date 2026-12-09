using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.Scheduling;
using ShadowBackup.Service.Updates;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The real service (<see cref="ServiceTestHost"/>, reading live files) on a <see cref="FakeClock"/> and
/// <see cref="FakeSystemEvents"/>, so a test drives its scheduler deterministically: it moves time, sleeps and wakes the
/// PC, switches power sources and restarts the service, and each step returns once the scheduler acted on it.
/// </summary>
internal sealed class ScheduledService : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TestPatience.ServiceAction;

    private ScheduledService(ServiceTestHost host, FakeClock clock, FakeSystemEvents events)
    {
        Host = host;
        Clock = clock;
        Events = events;
    }

    public ServiceTestHost Host { get; }

    public FakeClock Clock { get; }

    public FakeSystemEvents Events { get; }

    private PlanScheduler Scheduler => Host.Services.GetRequiredService<PlanScheduler>();

    /// <summary>
    /// Starts the service at <paramref name="start"/> in <paramref name="zone"/>; <paramref name="configure"/> may replace
    /// more services, and <paramref name="settings"/> override configuration keys (as <see cref="ServiceTestHost.StartAsync(string[])"/>).
    /// </summary>
    public static async Task<ScheduledService> StartAsync(
        DateTimeOffset start, TimeZoneInfo zone, Action<IServiceCollection>? configure = null, params string[] settings)
    {
        var clock = new FakeClock(start, zone);
        var events = new FakeSystemEvents();
        var host = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
            services.RemoveAll<ISystemEvents>();
            services.AddSingleton<ISystemEvents>(events);
            configure?.Invoke(services);
        }, settings);
        var service = new ScheduledService(host, clock, events);
        await service.SettledAsync(parkedBefore: 0);
        return service;
    }

    /// <summary>
    /// Moves time forward by <paramref name="by"/>, letting the scheduler act at every point it wakes up on the way. Runs
    /// and Update checks take no time: before each move it waits until none is in progress, so one started on the way ends
    /// before the next due time comes (otherwise that due time would coalesce into a follow-up starting whenever the run
    /// ends, and a check would be stamped with a later time than its slot).
    /// </summary>
    public Task AdvanceAsync(TimeSpan by) => AdvanceAsync(by, runsTakeNoTime: true);

    /// <summary>Moves time forward as <see cref="AdvanceAsync(TimeSpan)"/> does, but while runs are in progress (a test holds one).</summary>
    public Task AdvanceWhileRunningAsync(TimeSpan by) => AdvanceAsync(by, runsTakeNoTime: false);

    /// <summary>Moves time forward to <paramref name="at"/> as <see cref="AdvanceAsync(TimeSpan)"/> does.</summary>
    public Task AdvanceToAsync(DateTimeOffset at) => AdvanceAsync(at - Clock.GetUtcNow());

    private async Task AdvanceAsync(TimeSpan by, bool runsTakeNoTime)
    {
        var remaining = by;
        while (Clock.NextTimerIn is { } next && next <= remaining)
        {
            if (runsTakeNoTime)
            {
                await NoRunInProgressAsync();
            }

            var parked = Scheduler.Parked;
            Clock.Advance(next);
            remaining -= next;
            await SettledAsync(parked);
        }

        if (remaining > TimeSpan.Zero)
        {
            if (runsTakeNoTime)
            {
                await NoRunInProgressAsync();
            }

            Clock.Advance(remaining);
        }
    }

    /// <summary>The PC sleeps for <paramref name="duration"/> (timers stand still) and wakes up.</summary>
    public async Task SleepAsync(TimeSpan duration)
    {
        Events.Suspend();
        Clock.SetClock(Clock.GetUtcNow() + duration);
        await ActAsync(Events.Resume);
    }

    /// <summary>Raises a system event (or makes another change the scheduler is told about) and waits for the scheduler's pass.</summary>
    public async Task ActAsync(Action change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var parked = Scheduler.Parked;
        change();
        await SettledAsync(parked);
    }

    /// <summary>Makes a change that wakes the scheduler once (saving, pausing or resuming a plan) and waits for its pass.</summary>
    public async Task ActAsync(Func<Task> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var parked = Scheduler.Parked;
        await change();
        await SettledAsync(parked);
    }

    /// <summary>Runs the CLI against the service as a change that wakes the scheduler (see <see cref="ActAsync(Func{Task})"/>).</summary>
    public async Task<CliResult> CliActAsync(params string[] args)
    {
        CliResult? result = null;
        await ActAsync(async () => result = await Host.Cli().RunAsync(args));
        Assert.True(result!.ExitCode == ExitCode.Success, result.Error);
        return result;
    }

    /// <summary>A stand-in for the tray app of session <paramref name="sessionId"/>; nothing is reported until <see cref="ReportIdleAsync"/>.</summary>
    public FakeIdleReporter IdleReporter(uint sessionId) => new(Host.CreateChannel(), sessionId);

    /// <summary>Sends an idle report and waits for the scheduler's pass after it (every report wakes the scheduler).</summary>
    public Task ReportIdleAsync(FakeIdleReporter reporter, TimeSpan idle)
    {
        ArgumentNullException.ThrowIfNull(reporter);
        return ActAsync(() => reporter.ReportAsync(idle));
    }

    /// <summary>Closes the reporter's stream (the tray app exits) and waits for the scheduler's pass after it.</summary>
    public Task CloseReporterAsync(FakeIdleReporter reporter)
    {
        ArgumentNullException.ThrowIfNull(reporter);
        return ActAsync(reporter.CloseAsync);
    }

    /// <summary>The service stops, the PC is off for <paramref name="offFor"/>, and the service starts again.</summary>
    public async Task RebootAsync(TimeSpan offFor)
    {
        await Host.StopAsync();
        Clock.SetClock(Clock.GetUtcNow() + offFor);
        await Host.RestartAsync();
        await SettledAsync(parkedBefore: 0);
    }

    /// <summary>Waits until at least <paramref name="count"/> backup runs ended, and returns every backup run, oldest first.</summary>
    public Task<IReadOnlyList<RunInfo>> WaitForEndedRunsAsync(int count) => WaitForEndedRunsAsync(count, RunKind.Backup);

    /// <summary>Waits until at least <paramref name="count"/> runs of <paramref name="kind"/> ended, and returns every run of that kind, oldest first.</summary>
    public async Task<IReadOnlyList<RunInfo>> WaitForEndedRunsAsync(int count, RunKind kind)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (true)
        {
            var runs = (await AllRunsAsync()).Where(r => r.Kind == kind).ToList();
            if (runs.Count(r => r.Status != RunStatus.Running) >= count)
            {
                return runs;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    /// <summary>
    /// Every backup run in history, oldest first. The forget after each plan backup and the repository's maintenance runs
    /// are left out: <see cref="AllRunsAsync"/> has them.
    /// </summary>
    public async Task<IReadOnlyList<RunInfo>> RunsAsync() => [.. (await AllRunsAsync()).Where(r => r.Kind == RunKind.Backup)];

    /// <summary>Every run in history, of every kind, oldest first.</summary>
    public async Task<IReadOnlyList<RunInfo>> AllRunsAsync() =>
        [.. (await Host.RunsClient().ListAsync(new ListRunsRequest { Limit = 1000 }, cancellationToken: TestContext.Current.CancellationToken)).Runs.Reverse()];

    public ValueTask DisposeAsync() => Host.DisposeAsync();

    /// <summary>
    /// Waits until no run is in progress: no plan's backup or the forget after it, no repository's maintenance, and no
    /// other run (the gaps between a plan's backup and its forget, and between maintenance runs, count as in progress).
    /// </summary>
    private async Task NoRunInProgressAsync()
    {
        var runner = Host.Services.GetRequiredService<PlanRunner>();
        var maintenance = Host.Services.GetRequiredService<MaintenanceScheduler>();
        var coordinator = Host.Services.GetRequiredService<RunCoordinator>();
        var updates = Host.Services.GetRequiredService<UpdateChecker>();
        using var timeout = new CancellationTokenSource(Patience);
        while (runner.AnyRunning || maintenance.AnyRunning || coordinator.Active.Count > 0 || updates.AnyRunning)
        {
            await Task.Delay(5, timeout.Token);
        }
    }

    /// <summary>Waits until the scheduler finished a pass after the one it had finished when <paramref name="parkedBefore"/> was read.</summary>
    private async Task SettledAsync(long parkedBefore)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (Scheduler.Parked <= parkedBefore)
        {
            await Task.Delay(5, timeout.Token);
        }
    }
}
