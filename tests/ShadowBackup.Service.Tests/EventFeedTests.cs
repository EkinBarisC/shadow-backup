using System.Security.Principal;

using Microsoft.Extensions.DependencyInjection;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// <c>Events.Watch</c>: the service-wide feed Home, Activity, the tray and toasts follow. Its first message is the current
/// state; then runs, plans and repositories as they change, filtered by owner (ADR 0008), and consistent again after a
/// reconnect.
/// </summary>
public sealed class EventFeedTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    // Monday 1 June 2026, 10:00 UTC.
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string CurrentSid => WindowsIdentity.GetCurrent().User!.Value;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_first_message_is_the_current_state_with_runs_in_progress_plans_and_repositories()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs", "--daily", "21:30");
        var held = await CreatePlanAsync(service, "Held");
        File.WriteAllText(Path.Combine(held, "held.txt"), "held");
        using var run = new Contracts.Plans.PlansClient(service.CreateChannel()).Run(new RunPlanRequest { Plan = "Held" }, cancellationToken: Ct);
        await gate.Reached;

        using var feed = EventFeed.Watch(service.CreateChannel());
        var first = await feed.NextAsync();

        Assert.Equal(ServiceEvent.EventOneofCase.InitialState, first.EventCase);
        var active = Assert.Single(first.InitialState.ActiveRuns);
        Assert.Equal("Held", active.Run.PlanName);
        Assert.Equal(RunStatus.Running, active.Run.Status);
        Assert.Equal(["Docs", "Held"], first.InitialState.Plans.Select(p => p.Definition.Name).Order());
        var docs = first.InitialState.Plans.Single(p => p.Definition.Name == "Docs");
        Assert.NotNull(docs.NextRunAt);
        Assert.Null(docs.LastRun);
        Assert.Null(docs.LastSucceededAt);
        Assert.Equal(PlanWaitingReason.None, docs.WaitingReason);
        Assert.Equal("laptop", Assert.Single(first.InitialState.Repositories).Name);
        gate.Release();
    }

    [Fact]
    public async Task A_runs_lifecycle_arrives_as_started_progress_and_ended_and_its_plan_gets_its_last_run_and_success()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        using var feed = EventFeed.Watch(service.CreateChannel());
        await feed.NextAsync();

        using var run = new Contracts.Plans.PlansClient(service.CreateChannel()).Run(new RunPlanRequest { Plan = "Docs" }, cancellationToken: Ct);
        var started = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.RunStarted)).RunStarted;
        await gate.Reached;
        var progress = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.RunProgress)).RunProgress;
        gate.Release();
        var ended = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.RunEnded)).RunEnded;
        var plan = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.PlanChanged)).PlanChanged;

        Assert.Equal("Docs", started.PlanName);
        Assert.Equal(RunStatus.Running, started.Status);
        Assert.Equal(CurrentSid, started.OwnerSid);
        Assert.Equal(started.Id, progress.RunId);
        Assert.Equal(RunProgressEvent.ProgressOneofCase.Backup, progress.ProgressCase);
        Assert.StartsWith(source, progress.Backup.CurrentPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(started.Id, ended.Id);
        Assert.Equal(RunStatus.Succeeded, ended.Status);
        Assert.Equal(started.Id, plan.LastRun.Id);
        Assert.Equal(RunStatus.Succeeded, plan.LastRun.Status);
        Assert.Equal(ended.EndedAt.ToDateTimeOffset(), plan.LastSucceededAt.ToDateTimeOffset(), TimeSpan.FromMilliseconds(1));
        var afterEnd = feed.Received.SkipWhile(e => e.EventCase != ServiceEvent.EventOneofCase.RunEnded).Skip(1);
        Assert.DoesNotContain(afterEnd, e => e.EventCase == ServiceEvent.EventOneofCase.RunProgress);
    }

    [Fact]
    public async Task A_run_with_warnings_tells_its_warning_count_before_it_ends_and_counts_as_the_plans_last_success()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        var locked = Path.Combine(source, "locked.txt");
        File.WriteAllText(locked, "locked");
        using var feed = EventFeed.Watch(service.CreateChannel());
        await feed.NextAsync();

        // Held for writing, as the other locked-file tests do: an elevated run reads a file that is only held for
        // reading, even with no sharing.
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await service.Cli().RunAsync("plan", "run", "Docs");
            Assert.Equal(ExitCode.CompletedWithWarnings, result.ExitCode);
        }

        var warnings = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.RunWarnings)).RunWarnings;
        var ended = (await feed.NextAsync()).RunEnded;
        var plan = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.PlanChanged)).PlanChanged;

        Assert.Equal(ended.Id, warnings.RunId);
        Assert.Equal(1u, warnings.WarningCount);
        Assert.Equal(RunStatus.CompletedWithWarnings, ended.Status);
        Assert.Equal(ended.EndedAt.ToDateTimeOffset(), plan.LastSucceededAt.ToDateTimeOffset(), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Plans_created_edited_paused_resumed_and_deleted_arrive_as_plan_events()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        using var feed = EventFeed.Watch(service.CreateChannel());
        await feed.NextAsync();

        await CreatePlanAsync(service, "Docs", "--daily", "21:30");
        var created = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.PlanCreated)).PlanCreated;
        await CliAsync(service, "plan", "edit", "Docs", "--name", "Documents");
        var edited = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.PlanChanged)).PlanChanged;
        await CliAsync(service, "plan", "pause", "Documents");
        var paused = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.PlanPaused)).PlanPaused;
        await CliAsync(service, "plan", "resume", "Documents");
        var resumed = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.PlanResumed)).PlanResumed;
        await CliAsync(service, "plan", "delete", "Documents");
        var deleted = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.PlanDeleted)).PlanDeleted;

        Assert.Equal("Docs", created.Definition.Name);
        Assert.NotNull(created.NextRunAt);
        Assert.Equal(created.Id, edited.Id);
        Assert.Equal("Documents", edited.Definition.Name);
        Assert.True(paused.Paused);
        Assert.Null(paused.NextRunAt);
        Assert.False(resumed.Paused);
        Assert.NotNull(resumed.NextRunAt);
        Assert.Equal(created.Id, deleted.PlanId);
        Assert.Equal(CurrentSid, deleted.OwnerSid);
    }

    [Fact]
    public async Task A_removed_repository_arrives_as_a_repository_event()
    {
        Assert.SkipUnless(Elevation.IsElevated, "Removing a repository needs an administrator; it runs in the elevated CI leg.");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        using var feed = EventFeed.Watch(service.CreateChannel());
        var before = (await feed.NextAsync()).InitialState;

        await CliAsync(service, "repo", "remove", "laptop");
        var removed = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.RepositoryRemoved)).RepositoryRemoved;

        Assert.Equal(Assert.Single(before.Repositories).Id, removed.Id);
    }

    [Fact]
    public async Task A_repository_whose_key_is_forgotten_arrives_changed_for_every_member()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        using var feed = EventFeed.Watch(service.CreateChannel());
        await feed.NextAsync();

        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var added = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.RepositoryAdded)).RepositoryAdded;
        await CliAsync(service, "repo", "forget-key", "laptop");
        var changed = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.RepositoryChanged)).RepositoryChanged;

        Assert.Equal("laptop", added.Name);
        Assert.True(added.KeyStored);
        Assert.Equal(added.Id, changed.Id);
        Assert.False(changed.KeyStored);
    }

    [Fact]
    public async Task A_standard_user_gets_only_their_own_runs_and_plans_but_every_repository_event()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        var (feed, snapshot) = await WatchWhileAnotherAccountsPlanRunsAsync(service);
        using (feed)
        {
            Assert.Equal(["Mine"], snapshot.Plans.Select(p => p.Definition.Name));
            Assert.Contains(feed.Received, e => e.RunStarted?.PlanName == "Mine");
            Assert.Contains(feed.Received, e => e.RunEnded?.PlanName == "Mine");
            Assert.DoesNotContain(feed.Received, e => OwnerOf(e) == OtherSid);
        }

        // The other account's plan did run meanwhile.
        await using var db = StateDatabase.Open(service.Host.DataDirectory);
        Assert.Contains(db.Runs, r => r.OwnerSid == OtherSid && r.EndedAt != null);
    }

    [Fact]
    public async Task An_administrator_gets_every_accounts_runs_and_plans()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        var (feed, snapshot) = await WatchWhileAnotherAccountsPlanRunsAsync(service);
        using (feed)
        {
            Assert.Equal(["Mine", "Theirs"], snapshot.Plans.Select(p => p.Definition.Name).Order());
            Assert.Contains(feed.Received, e => e.RunStarted is { PlanName: "Theirs", OwnerSid: OtherSid });
            Assert.Contains(feed.Received, e => e.RunEnded is { PlanName: "Theirs", OwnerSid: OtherSid });
        }
    }

    [Fact]
    public async Task After_the_service_restarts_a_new_watch_starts_from_a_state_that_includes_what_happened_meanwhile()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var held = await CreatePlanAsync(service, "Held");
        File.WriteAllText(Path.Combine(held, "held.txt"), "held");
        await CreatePlanAsync(service, "Docs");
        var feed = EventFeed.Watch(service.CreateChannel());
        await feed.NextAsync();
        using var run = new Contracts.Plans.PlansClient(service.CreateChannel()).Run(new RunPlanRequest { Plan = "Held" }, cancellationToken: Ct);
        var started = (await feed.UntilAsync(e => e.EventCase == ServiceEvent.EventOneofCase.RunStarted)).RunStarted;
        await gate.Reached;

        await service.StopAsync();
        var ended = await Record.ExceptionAsync(() => feed.UntilAsync(_ => false));
        feed.Dispose();
        gate.Release();
        await service.StartAgainAsync();
        await CliAsync(service, "plan", "run", "Docs");
        using var again = EventFeed.Watch(service.CreateChannel());
        var snapshot = (await again.NextAsync()).InitialState;

        Assert.NotNull(ended);
        // Docs's backup may still be followed by its retention run; no backup is in progress any more.
        Assert.DoesNotContain(snapshot.ActiveRuns, r => r.Run.Kind == RunKind.Backup);
        var interrupted = snapshot.Plans.Single(p => p.Definition.Name == "Held");
        Assert.Equal(started.Id, interrupted.LastRun.Id);
        Assert.Equal(RunStatus.Interrupted, interrupted.LastRun.Status);
        Assert.Null(interrupted.LastSucceededAt);
        var docs = snapshot.Plans.Single(p => p.Definition.Name == "Docs");
        Assert.Equal(RunStatus.Succeeded, docs.LastRun.Status);
        Assert.NotNull(docs.LastSucceededAt);
    }

    /// <summary>
    /// A plan of the caller ("Mine") and one of another account ("Theirs", planted in the database) both run on their
    /// interval triggers while the caller watches; the feed is read up to a repository registered afterwards, which every
    /// member receives.
    /// </summary>
    private async Task<(EventFeed Feed, EventState State)> WatchWhileAnotherAccountsPlanRunsAsync(ScheduledService service)
    {
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var mine = _temp.Combine("Mine");
        Directory.CreateDirectory(mine);
        File.WriteAllText(Path.Combine(mine, "a.txt"), "Mine");
        await service.CliActAsync("plan", "create", "Mine", mine, "--repo", "laptop", "--every", "30m");
        var repository = (await service.Host.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories[0];
        await using (var db = StateDatabase.Open(service.Host.DataDirectory))
        {
            var plan = new State.PlanRecord
            {
                Id = Guid.NewGuid(),
                OwnerSid = OtherSid,
                Name = "Theirs",
                RepositoryId = Guid.Parse(repository.Id),
                Sources = [_temp.Combine("Mine")],
                KeepDaily = 30,
                CreatedAt = service.Clock.GetUtcNow(),
            };
            plan.Triggers.Add(new State.PlanTriggerRecord { Kind = State.TriggerKindValue.Interval, IntervalMinutes = 30, Sequence = 0 });
            db.Plans.Add(plan);
            await db.SaveChangesAsync(Ct);
        }

        // The scheduler counts the planted plan from its next pass.
        await service.ActAsync(service.Host.Services.GetRequiredService<Scheduling.PlanScheduler>().Wake);
        var feed = EventFeed.Watch(service.Host.CreateChannel());
        var snapshot = (await feed.NextAsync()).InitialState;
        await service.AdvanceAsync(TimeSpan.FromMinutes(30));

        // Moving on waits until both runs (and the forget after "Mine") ended.
        await service.AdvanceAsync(TimeSpan.FromSeconds(1));
        await service.Host.RegisterRepositoryAsync(_temp.Combine("marker"), "marker", Password);
        await feed.UntilAsync(e => e.RepositoryAdded?.Name == "marker");
        return (feed, snapshot);
    }

    private static string? OwnerOf(ServiceEvent e) => e.EventCase switch
    {
        ServiceEvent.EventOneofCase.RunStarted => e.RunStarted.OwnerSid,
        ServiceEvent.EventOneofCase.RunEnded => e.RunEnded.OwnerSid,
        ServiceEvent.EventOneofCase.PlanCreated => e.PlanCreated.OwnerSid,
        ServiceEvent.EventOneofCase.PlanChanged => e.PlanChanged.OwnerSid,
        ServiceEvent.EventOneofCase.PlanPaused => e.PlanPaused.OwnerSid,
        ServiceEvent.EventOneofCase.PlanResumed => e.PlanResumed.OwnerSid,
        ServiceEvent.EventOneofCase.PlanWaitingChanged => e.PlanWaitingChanged.OwnerSid,
        ServiceEvent.EventOneofCase.PlanDeleted => e.PlanDeleted.OwnerSid,
        _ => null,
    };

    private static async Task CliAsync(ServiceTestHost service, params string[] args)
    {
        var result = await service.Cli().RunAsync(args);
        Assert.True(result.ExitCode == ExitCode.Success, result.Error);
    }

    /// <summary>Creates a plan backing up a new folder named after it into "laptop"; returns the folder.</summary>
    private async Task<string> CreatePlanAsync(ServiceTestHost service, string name, params string[] options)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), name);
        var created = await service.Cli().RunAsync(["plan", "create", name, source, "--repo", "laptop", .. options]);
        Assert.True(created.ExitCode == ExitCode.Success, created.Error);
        return source;
    }
}
