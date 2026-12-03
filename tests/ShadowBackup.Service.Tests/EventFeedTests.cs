using System.Security.Principal;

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

        Assert.Equal(ServiceEvent.EventOneofCase.Snapshot, first.EventCase);
        var active = Assert.Single(first.Snapshot.ActiveRuns);
        Assert.Equal("Held", active.Run.PlanName);
        Assert.Equal(RunStatus.Running, active.Run.Status);
        Assert.Equal(["Docs", "Held"], first.Snapshot.Plans.Select(p => p.Definition.Name).Order());
        var docs = first.Snapshot.Plans.Single(p => p.Definition.Name == "Docs");
        Assert.NotNull(docs.NextRunAt);
        Assert.Null(docs.LastRun);
        Assert.Null(docs.LastSucceededAt);
        Assert.Equal(PlanWaitingReason.None, docs.WaitingReason);
        Assert.Equal("laptop", Assert.Single(first.Snapshot.Repositories).Name);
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

        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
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
        var before = (await feed.NextAsync()).Snapshot;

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
