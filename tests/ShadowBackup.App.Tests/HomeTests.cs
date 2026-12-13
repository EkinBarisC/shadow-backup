using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

/// <summary>
/// Home, over the real service: one overall status, each plan's last success, next run and what it waits for, runs in
/// progress with live progress and cancel, "Back up now", what needs attention; kept current by <c>Events.Watch</c>.
/// </summary>
public sealed class HomeTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    // Monday 1 June 2026, 10:00 UTC.
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_overall_status_follows_the_plans_never_run_then_succeeded_then_failed()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var repository = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(repository, "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.NotProtected, "Home says nothing is protected without plans");
        var noPlans = await app.OnUi(() => app.Home.StatusDetail);

        var source = await CreatePlanAsync(service, "Docs");
        var docs = await PlanAsync(app, "Docs");
        var neverRun = await app.OnUi(() => (app.Home.Status, docs.LastSuccess));
        await CliAsync(service, "plan", "run", "Docs");
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.Protected, "the plan's backup makes Home protected");
        var succeeded = await app.OnUi(() => (app.Home.StatusText, docs.LastSuccess, app.Home.Attention.Count));
        Directory.Delete(source, recursive: true);
        Assert.Equal(ExitCode.Failure, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.NeedsAttention, "the failed backup needs attention");

        Assert.Equal("No backup plan is set up yet.", noPlans);
        Assert.Equal((ProtectionStatus.NotProtected, "Last backup: never"), neverRun);
        Assert.Equal("You're protected", succeeded.StatusText);
        Assert.StartsWith("Last backup: ", succeeded.LastSuccess, StringComparison.Ordinal);
        Assert.NotEqual("Last backup: never", succeeded.LastSuccess);
        Assert.Equal(0, succeeded.Count);
        Assert.Equal("Needs attention", await app.OnUi(() => app.Home.StatusText));
        var attention = Assert.Single(await app.OnUi(() => app.Home.Attention.ToList()));
        Assert.StartsWith("The last backup of Docs failed: ", attention.Text, StringComparison.Ordinal);
        Assert.Equal(succeeded.LastSuccess, await app.OnUi(() => docs.LastSuccess));
    }

    [Fact]
    public async Task A_repository_whose_key_was_forgotten_needs_attention()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs");
        await CliAsync(service, "plan", "run", "Docs");
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.Protected, "Home is protected");

        await CliAsync(service, "repo", "forget-key", "laptop");
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.NeedsAttention, "the forgotten key needs attention");

        var attention = Assert.Single(await app.OnUi(() => app.Home.Attention.ToList()));
        Assert.Equal(
            "The service no longer holds the key of repository laptop, so its plans cannot run. Add the repository again with its password.",
            attention.Text);
    }

    [Fact]
    public async Task Back_up_now_shows_the_run_with_live_progress_and_cancel_stops_it()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        await using var app = await TestApp.StartAsync(service);
        var docs = await PlanAsync(app, "Docs");

        await app.OnUi(() => docs.BackUpNowCommand.Execute(null));
        await gate.Reached;
        await app.UntilAsync(() => app.Home.Runs.Count == 1 && app.Home.Runs[0].CurrentPath.Length > 0, "the run shows its progress");
        var run = await app.OnUi(() => app.Home.Runs[0]);
        var live = await app.OnUi(() => (run.Title, run.FilesText, run.BytesText, run.CurrentPath, docs.IsRunning, run.ShowsOwner));
        await app.OnUi(() => run.CancelCommand.Execute(null));
        await app.UntilAsync(() => app.Home.Runs.Count == 0, "the cancelled run leaves Home");
        gate.Release();

        Assert.Equal("Backing up Docs", live.Title);
        Assert.Matches(@"^\d+ files?$", live.FilesText);
        Assert.Matches(@"^([\d,]+ bytes|\d+\.\d KB) read$", live.BytesText);
        Assert.StartsWith(source, live.CurrentPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(live.IsRunning);

        // An administrator sees every account's runs, so each is marked with its owner.
        Assert.Equal(Elevation.IsElevated, live.ShowsOwner);
        Assert.False(await app.OnUi(() => docs.IsRunning));
        await app.UntilAsync(() => docs.LastRunStatus == RunStatus.Cancelled, "the plan's last run is the cancelled one");
        Assert.Equal(ProtectionStatus.NotProtected, await app.OnUi(() => app.Home.Status));
        Assert.True(app.Ui.LongestWorkItem < TimeSpan.FromMilliseconds(200), $"The UI thread was blocked for {app.Ui.LongestWorkItem.TotalMilliseconds:0} ms.");
    }

    [Fact]
    public async Task A_running_backup_shows_scanned_changed_and_speed_as_separate_values()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc, ServiceTestHost.ReadLiveThrough(gate));
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = _temp.Combine("Docs");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), new string('a', 1000));
        await service.CliActAsync("plan", "create", "Docs", source, "--repo", "laptop");
        await CliAsync(service.Host, "plan", "run", "Docs");

        // The second backup reuses the unchanged a.txt, reads the new b.txt, and holds at held.txt.
        File.WriteAllText(Path.Combine(source, "b.txt"), new string('b', 6000));
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        var clock = new FakeClock(June1, TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service.Host, clock: clock);
        var docs = await PlanAsync(app, "Docs");
        await app.OnUi(() => docs.BackUpNowCommand.Execute(null));
        await gate.Reached;
        await app.UntilAsync(() => app.Home.Runs.Count == 1 && app.Home.Runs[0].ScannedFiles == 2 && app.Home.Runs[0].HasPercent, "the run shows what it scanned and its percent once counted");
        var run = await app.OnUi(() => app.Home.Runs[0]);
        var started = await app.OnUi(() => (
            run.ScannedBytes, run.ChangedBytes, run.WrittenBytes, run.ScannedText, run.ChangedText, run.SpeedText, run.PercentText, run.HasWritten, run.StartedText));
        clock.Advance(TimeSpan.FromMinutes(1));
        await app.UntilAsync(() => run.SpeedText.Length > 0, "the run's speed is known once time passed");
        var speed = await app.OnUi(() => (run.BytesPerSecond, run.SpeedText));
        await app.OnUi(() => run.CancelCommand.Execute(null));
        await app.UntilAsync(() => app.Home.Runs.Count == 0, "the stopped run leaves Home");
        gate.Release();

        // 7,000 of the 7,004 bytes the sources hold (held.txt is still to read).
        Assert.Equal((7000L, (long?)6000, (long?)0, "2 files · 6.8 KB", "5.9 KB", string.Empty, "99%", true, "Started at 6/1/2026 10:00 AM"), started);
        Assert.Equal(((double?)100, "100 bytes/s"), speed);
    }

    [Fact]
    public async Task A_running_backup_shows_what_it_has_written_to_the_repository_so_far()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = _temp.Combine("Docs");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), new string('a', 1000));
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        await CliAsync(service, "plan", "create", "Docs", source, "--repo", "laptop");
        await using var app = await TestApp.StartAsync(service);
        var docs = await PlanAsync(app, "Docs");

        await app.OnUi(() => docs.BackUpNowCommand.Execute(null));
        await gate.Reached;
        await app.UntilAsync(() => app.Home.Runs.Count == 1 && app.Home.Runs[0].ScannedFiles == 1, "the run shows what it scanned");
        var run = await app.OnUi(() => app.Home.Runs[0]);
        var written = await app.OnUi(() => (run.HasWritten, run.WrittenBytes, run.WrittenText));
        await app.OnUi(() => run.CancelCommand.Execute(null));
        await app.UntilAsync(() => app.Home.Runs.Count == 0, "the stopped run leaves Home");
        gate.Release();

        // Packs are written as they fill, so a small backup held mid-run has written nothing to the repository yet.
        Assert.Equal((true, (long?)0, "0 bytes"), written);
    }

    [Fact]
    public async Task A_running_backup_says_Scanning_with_no_percent_until_its_sources_are_counted()
    {
        var gate = GatedFileSystem.HoldingClassifyOf("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        await using var app = await TestApp.StartAsync(service);
        var docs = await PlanAsync(app, "Docs");

        await app.OnUi(() => docs.BackUpNowCommand.Execute(null));
        await gate.Reached;
        await app.UntilAsync(() => app.Home.Runs.Count == 1 && app.Home.Runs[0].ScannedFiles == 1, "the run shows what it scanned");
        var run = await app.OnUi(() => app.Home.Runs[0]);
        var scanning = await app.OnUi(() => (run.IsScanning, run.HasPercent, run.PercentText, run.TimeLeftText));
        gate.Release();
        await app.UntilAsync(() => app.Home.Runs.Count == 0, "the run ends");

        Assert.Equal((true, false, "Scanning…", string.Empty), scanning);
    }

    [Fact]
    public async Task A_backup_whose_count_failed_shows_neither_Scanning_nor_a_percent()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(new CountBreakingFileSystem(gate)));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        await using var app = await TestApp.StartAsync(service);
        var docs = await PlanAsync(app, "Docs");

        await app.OnUi(() => docs.BackUpNowCommand.Execute(null));
        await gate.Reached;
        await app.UntilAsync(
            () => app.Session.Live.ActiveRuns.Values.SingleOrDefault()?.Progress?.Backup is { CountingFailed: true, Files: 1 } && app.Home.Runs.Count == 1 && app.Home.Runs[0].ScannedFiles == 1,
            "the run shows what it scanned after its count failed");
        var run = await app.OnUi(() => app.Home.Runs[0]);
        var shown = await app.OnUi(() => (run.IsScanning, run.HasPercent, run.HasPercentText, run.TimeLeftText));
        gate.Release();
        await app.UntilAsync(() => app.Home.Runs.Count == 0, "the run ends");

        Assert.Equal((false, false, false, string.Empty), shown);
    }

    [Fact]
    public async Task Home_opened_partway_through_a_backup_shows_its_percent_straight_away()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        using var backup = new Contracts.Plans.PlansClient(service.CreateChannel()).Run(new RunPlanRequest { Plan = "Docs" }, cancellationToken: Ct);
        await gate.Reached.WaitAsync(Ct);
        while (await backup.ResponseStream.MoveNext(Ct) && !(backup.ResponseStream.Current.Progress is { CountingFinished: true, Files: 1 }))
        {
        }

        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Home.Runs.Count == 1, "Home shows the run in progress");
        var first = await app.OnUi(() => (app.Home.Runs[0].HasPercent, app.Home.Runs[0].IsScanning, app.Home.Runs[0].PercentText));
        gate.Release();

        // "Docs" (4 bytes) of the 8 bytes the sources hold.
        Assert.Equal((true, false, "50%"), first);
    }

    [Fact]
    public async Task A_running_backup_shows_about_how_long_is_left_at_its_recent_rate()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        var clock = new FakeClock(June1, TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service, liveClock: clock);
        var docs = await PlanAsync(app, "Docs");
        await app.OnUi(() => docs.BackUpNowCommand.Execute(null));
        await gate.Reached;
        await app.UntilAsync(() => app.Home.Runs.Count == 1 && app.Home.Runs[0].HasPercent && app.Home.Runs[0].ScannedFiles == 1, "the run shows its percent once counted");
        var run = await app.OnUi(() => app.Home.Runs[0]);
        var counted = await app.OnUi(() => (run.PercentText, run.TimeLeftText));

        // A minute on, the feed says 600 more bytes are done of 6,604: 10 bytes a second, so 6,000 bytes take 10 minutes.
        clock.Advance(TimeSpan.FromMinutes(1));
        await app.OnUi(() => app.Session.Live.Apply(BackupProgressOf(run.Id, done: 604, total: 6604)));
        var later = await app.OnUi(() => (run.PercentText, run.TimeLeftText, app.Session.Live.TimeLeftOf(run.Id)));
        await app.OnUi(() => run.CancelCommand.Execute(null));
        gate.Release();
        await app.UntilAsync(() => app.Home.Runs.Count == 0, "the stopped run leaves Home");

        Assert.Equal(("50%", string.Empty), counted);
        Assert.Equal(("9%", "about 10 minutes left", (TimeSpan?)TimeSpan.FromMinutes(10)), later);
    }

    [Fact]
    public async Task A_closed_warning_stays_hidden_for_the_session_and_returns_when_the_problem_comes_back()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        await using var app = await TestApp.StartAsync(service);
        await PlanAsync(app, "Docs");
        await CliAsync(service, "plan", "run", "Docs");
        Directory.Delete(source, recursive: true);
        Assert.Equal(ExitCode.Failure, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);
        await app.UntilAsync(() => app.Home.Attention.Count == 1, "the failed backup shows a warning");
        var failed = await app.OnUi(() => app.Home.Attention[0]);

        await app.OnUi(() => app.Home.DismissAttention(failed));
        var closed = await app.OnUi(() => (app.Home.Attention.Count, app.Home.HasAttention, app.Home.Status));
        Assert.Equal(ExitCode.Failure, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);
        await app.UntilAsync(() => app.Home.Plans[0].LastRunStatus == RunStatus.Failed, "the second failure reaches Home");
        var stillFailing = await app.OnUi(() => app.Home.Attention.Count);

        // The problem goes away and comes back: its warning shows again.
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "Docs");
        await CliAsync(service, "plan", "run", "Docs");
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.Protected, "the successful backup clears the problem");
        Directory.Delete(source, recursive: true);
        Assert.Equal(ExitCode.Failure, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);
        await app.UntilAsync(() => app.Home.Attention.Count == 1, "the warning returns with the problem");

        // Closed again, it returns after the app reconnects to the service.
        await app.OnUi(() => app.Home.DismissAttention(app.Home.Attention[0]));
        var closedAgain = await app.OnUi(() => app.Home.Attention.Count);
        await service.StopAsync();
        await app.UntilAsync(() => app.Shell.IsConnectionProblem, "the app notices the service is gone");
        await service.StartAgainAsync();
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.UntilAsync(() => app.Home.Attention.Count == 1, "the warning returns after reconnecting");

        Assert.Equal((AttentionKind.FailedRun, "Details", PageKind.Activity), (failed.Kind, failed.ActionText, failed.ActionPage));
        Assert.Equal((0, false, ProtectionStatus.NeedsAttention), closed);
        Assert.Equal(0, stillFailing);
        Assert.Equal(0, closedAgain);
    }

    [Fact]
    public async Task Back_up_now_of_a_plan_whose_repository_is_gone_shows_the_services_reason()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs");
        await using var app = await TestApp.StartAsync(service);
        var docs = await PlanAsync(app, "Docs");
        await using (var db = StateDatabase.Open(service.DataDirectory))
        {
            db.Repositories.RemoveRange(db.Repositories);
            await db.SaveChangesAsync(Ct);
        }

        var hadError = await app.OnUi(() => app.Home.HasError);

        await app.OnUi(() => docs.BackUpNowCommand.Execute(null));
        await app.UntilAsync(() => app.Home.ErrorMessage.Length > 0, "Home shows why the backup did not start");

        Assert.Contains("is no longer registered with the service", await app.OnUi(() => app.Home.ErrorMessage), StringComparison.Ordinal);
        Assert.False(hadError);
        Assert.True(await app.OnUi(() => app.Home.HasError));
    }

    [Fact]
    public async Task A_plan_waiting_for_AC_power_says_so_on_Home()
    {
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = _temp.Combine("Docs");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "Docs");

        // Through the scheduler's pass, so its timer for the plan is set before time moves.
        await service.CliActAsync("plan", "create", "Docs", source, "--repo", "laptop", "--every", "30m", "--not-on-battery");
        await using var app = await TestApp.StartAsync(service.Host);
        var docs = await PlanAsync(app, "Docs");
        var scheduled = await app.OnUi(() => (docs.NextRun, docs.IsWaiting));

        await service.ActAsync(() => service.Events.SwitchToBattery(true));
        await service.AdvanceAsync(TimeSpan.FromMinutes(30));
        await app.UntilAsync(() => docs.IsWaiting, "the plan waits for AC power");
        var waiting = await app.OnUi(() => docs.Waiting);
        await service.ActAsync(() => service.Events.SwitchToBattery(false));
        await app.UntilAsync(() => !docs.IsWaiting, "the plan stops waiting on AC power");

        Assert.StartsWith("Next backup: ", scheduled.NextRun, StringComparison.Ordinal);
        Assert.False(scheduled.IsWaiting);
        Assert.Equal("Waiting for AC power", waiting);
    }

    [Fact]
    public async Task Home_recovers_after_the_service_restarts_and_shows_what_happened_meanwhile()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs");
        await using var app = await TestApp.StartAsync(service);
        await PlanAsync(app, "Docs");

        await service.StopAsync();
        await app.UntilAsync(() => app.Shell.IsConnectionProblem, "the app notices the service is gone");
        await service.StartAgainAsync();
        await CliAsync(service, "plan", "run", "Docs");
        await CreatePlanAsync(service, "Pictures");
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.UntilAsync(() => app.Home.Plans.Count == 2 && app.Home.Status == ProtectionStatus.NotProtected, "Home shows the new plan");
        await CliAsync(service, "plan", "run", "Pictures");

        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.Protected, "Home follows runs after the restart");
        Assert.All(await app.OnUi(() => app.Home.Plans.Select(p => p.LastSuccess).ToList()), text => Assert.NotEqual("Last backup: never", text));
    }

    [Fact]
    public async Task An_administrator_sees_every_accounts_plans_marked_with_their_owner()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Mine");
        var repository = (await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories[0];
        await using (var db = StateDatabase.Open(service.DataDirectory))
        {
            db.Plans.Add(new Service.State.PlanRecord
            {
                Id = Guid.NewGuid(),
                OwnerSid = OtherSid,
                Name = "Theirs",
                RepositoryId = Guid.Parse(repository.Id),
                Sources = [_temp.Combine("Mine")],
                KeepDaily = 30,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        }

        await using var app = await TestApp.StartAsync(service);
        var theirs = await PlanAsync(app, "Theirs");
        var mine = await PlanAsync(app, "Mine");

        Assert.True(await app.OnUi(() => theirs.ShowsOwner));
        Assert.Equal($"Owner: {OtherSid}", await app.OnUi(() => theirs.Owner));
        Assert.True(await app.OnUi(() => mine.ShowsOwner));
        Assert.Equal($"Owner: {System.Security.Principal.WindowsIdentity.GetCurrent().Name}", await app.OnUi(() => mine.Owner));
    }

    [Fact]
    public async Task A_standard_user_sees_their_plans_without_an_owner_mark()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Mine");
        await using var app = await TestApp.StartAsync(service);

        var mine = await PlanAsync(app, "Mine");

        Assert.False(await app.OnUi(() => mine.ShowsOwner));
    }

    [Fact]
    public async Task Home_shows_each_repositorys_usage_and_warns_when_its_destination_is_nearly_full()
    {
        const long GiB = 1024L * 1024 * 1024;
        var space = new FixedDestinationSpace(free: 40 * GiB, total: 100 * GiB);
        await using var service = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            space.Replace(services);
        });
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs");
        await using var app = await TestApp.StartAsync(service);
        await CliAsync(service, "plan", "run", "Docs");
        await app.UntilAsync(
            () => app.Home.Status == ProtectionStatus.Protected && app.Home.Repositories.Count == 1 && app.Home.Repositories[0].UsageText.StartsWith("The repository takes ", StringComparison.Ordinal),
            "Home shows the repository's usage after the backup");
        var roomy = await app.OnUi(() => (app.Home.Repositories[0].Name, app.Home.Repositories[0].UsageText, app.Home.Repositories[0].IsNearlyFull));

        space.Free = 3 * GiB;
        await CliAsync(service, "plan", "run", "Docs");
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.NeedsAttention, "the nearly full destination needs attention");

        Assert.Equal("laptop", roomy.Name);
        Assert.Matches(@"^The repository takes [\d.,]+ (bytes|KB); 40\.0 GB free of 100\.0 GB$", roomy.UsageText);
        Assert.False(roomy.IsNearlyFull);
        Assert.True(await app.OnUi(() => app.Home.Repositories[0].IsNearlyFull));
        var attention = Assert.Single(await app.OnUi(() => app.Home.Attention.ToList()));
        Assert.Equal(AttentionKind.DestinationNearlyFull, attention.Kind);
        Assert.Equal("The destination of repository laptop is nearly full: 3.0 GB free of 100.0 GB.", attention.Text);
    }

    [Fact]
    public async Task A_plan_without_a_backup_yet_shows_the_first_run_state_with_when_it_runs()
    {
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = _temp.Combine("Docs");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "Docs");
        await service.CliActAsync("plan", "create", "Docs", source, "--repo", "laptop", "--daily", "12:00");
        await using var app = await TestApp.StartAsync(service.Host, clock: new FakeClock(June1, TimeZoneInfo.Utc));
        var docs = await PlanAsync(app, "Docs");

        var hero = await app.OnUi(() => (
            app.Home.IsFirstRun, app.Home.IsOverdue, app.Home.HasTimeline, app.Home.StatusText,
            app.Home.LastSuccessAt, app.Home.LastSuccessAgo, app.Home.NextRunAt, app.Home.HeroDetail));
        var row = await app.OnUi(() => (docs.State, docs.StateText));

        Assert.True(hero.IsFirstRun);
        Assert.False(hero.IsOverdue);
        Assert.False(hero.HasTimeline);
        Assert.Equal("No backup yet", hero.StatusText);
        Assert.Null(hero.LastSuccessAt);
        Assert.Equal("None yet", hero.LastSuccessAgo);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), hero.NextRunAt);
        Assert.Equal(
            "The Docs plan runs for the first time 6/1/2026 12:00 PM. The first backup can take a few hours; later ones copy only what changed.",
            hero.HeroDetail);
        Assert.Equal((HomePlanState.Waiting, "Waiting"), row);
    }

    [Fact]
    public async Task Back_up_now_on_the_hero_ends_the_first_run_and_Home_says_when_the_last_backup_was()
    {
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = _temp.Combine("Docs");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "Docs");
        await service.CliActAsync("plan", "create", "Docs", source, "--repo", "laptop", "--daily", "12:00");
        var clock = new FakeClock(June1, TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service.Host, clock: clock);
        var docs = await PlanAsync(app, "Docs");

        await app.OnUi(() => app.Home.BackUpNowCommand.ExecuteAsync(null));
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.Protected, "the first backup makes Home protected");
        var protectedNow = await app.OnUi(() => (
            app.Home.IsFirstRun, app.Home.IsOverdue, app.Home.HasTimeline, app.Home.StatusText,
            app.Home.LastSuccessAt, app.Home.LastSuccessAgo, app.Home.HeroDetail, app.Home.TimelinePosition, docs.State, docs.StateText));
        clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(28));
        await app.UntilAsync(() => app.Home.LastSuccessAgo != protectedNow.LastSuccessAgo, "the hero's relative time moves with the clock");

        Assert.Equal(
            (false, false, true, "You're protected", (DateTimeOffset?)June1, "just now", "6/1/2026 10:00 AM · Docs · next backup 6/1/2026 12:00 PM", 0.0, HomePlanState.Done, "Done"),
            protectedNow);
        Assert.Equal("1 h 28 min ago", await app.OnUi(() => app.Home.LastSuccessAgo));
        Assert.False(await app.OnUi(() => app.Home.IsOverdue));
    }

    [Fact]
    public async Task A_daily_plan_is_overdue_once_a_day_and_the_grace_passed_without_a_backup()
    {
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = _temp.Combine("Docs");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "Docs");
        await service.CliActAsync("plan", "create", "Docs", source, "--repo", "laptop", "--daily", "12:00");
        await CliAsync(service.Host, "plan", "run", "Docs");
        var clock = new FakeClock(June1, TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service.Host, clock: clock);
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.Protected, "the backup makes Home protected");
        var docs = await PlanAsync(app, "Docs");

        // The service's scheduler stands still, so the 12:00 runs never come; only the app's clock moves.
        clock.Advance(TimeSpan.FromDays(1));
        await Task.Delay(200, Ct);
        var afterADay = await app.OnUi(() => (app.Home.IsOverdue, app.Home.Status, docs.IsOverdue));
        clock.Advance(TimeSpan.FromHours(2));
        await app.UntilAsync(() => app.Home.IsOverdue, "Home marks the backup overdue");

        Assert.Equal((false, ProtectionStatus.Protected, false), afterADay);
        var overdue = await app.OnUi(() => (app.Home.Status, app.Home.StatusText, app.Home.StatusDetail, app.Home.LastSuccessAgo, docs.IsOverdue));
        Assert.Equal(
            (ProtectionStatus.NeedsAttention, "Your backup is overdue", "The last backup of Docs is older than its schedule allows.", "1 day ago", true),
            overdue);
    }

    [Fact]
    public async Task A_stopped_service_shows_its_own_warning_that_stays_closed_for_the_session_and_returns_when_it_stops_again()
    {
        var installed = InstalledServiceState.Running;
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs");
        await CliAsync(service, "plan", "run", "Docs");
        await using var app = await TestApp.StartAsync(service, options => options with { QueryInstalledService = () => installed });
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.Protected, "Home is protected");

        installed = InstalledServiceState.Stopped;
        await service.StopAsync();
        await app.UntilStateAsync(ServiceConnectionState.NotRunning);
        await app.UntilAsync(() => app.Home.Attention.Count == 1, "Home warns the service is not running");
        var stopped = await app.OnUi(() => (app.Home.Attention[0], app.Home.Status));

        await app.OnUi(() => app.Home.DismissAttention(stopped.Item1));
        var closed = await app.OnUi(() => app.Home.Attention.Count);

        // Back, then stopped again: the warning returns with the problem.
        installed = InstalledServiceState.Running;
        await service.StartAgainAsync();
        await app.UntilAsync(() => app.Session.State == ServiceConnectionState.Connected && app.Home.Status == ProtectionStatus.Protected, "Home is protected again");
        var connected = await app.OnUi(() => app.Home.Attention.Count);
        installed = InstalledServiceState.Stopped;
        await service.StopAsync();
        await app.UntilAsync(() => app.Home.Attention.Count == 1, "the warning returns when the service stops again");

        Assert.Equal(
            (AttentionKind.ServiceNotRunning, "The Shadow Backup service is not running, so no backup can run. Start the \"Shadow Backup\" service in Services (services.msc), or restart your PC.", "Show service status", PageKind.Settings),
            (stopped.Item1.Kind, stopped.Item1.Text, stopped.Item1.ActionText, stopped.Item1.ActionPage));
        Assert.Equal(ProtectionStatus.NeedsAttention, stopped.Status);
        Assert.Equal(0, closed);
        Assert.Equal(0, connected);
    }

    [Fact]
    public async Task A_paused_plan_is_never_overdue()
    {
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = _temp.Combine("Docs");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "Docs");
        await service.CliActAsync("plan", "create", "Docs", source, "--repo", "laptop", "--daily", "12:00");
        await CliAsync(service.Host, "plan", "run", "Docs");
        await service.CliActAsync("plan", "pause", "Docs");
        var clock = new FakeClock(June1, TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service.Host, clock: clock);
        await app.UntilAsync(() => app.Session.Live.Plans.Values.All(p => p.Paused), "Home knows the plan is paused");
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.Protected, "the backup makes Home protected");
        var docs = await PlanAsync(app, "Docs");

        // Long past the daily interval plus the grace: a running plan would be overdue by now.
        clock.Advance(TimeSpan.FromDays(3));
        await app.UntilAsync(() => app.Home.LastSuccessAgo == "3 days ago", "Home looked at the clock again");

        var paused = await app.OnUi(() => (app.Home.IsOverdue, app.Home.Status, app.Home.StatusText, docs.IsOverdue));
        Assert.Equal((false, ProtectionStatus.Protected, "You're protected", false), paused);
    }

    /// <summary>A backup's progress as the feed reports it once its sources are counted: <paramref name="done"/> of <paramref name="total"/> bytes.</summary>
    internal static ServiceEvent BackupProgressOf(string runId, long done, long total) => new()
    {
        RunProgress = new RunProgressEvent
        {
            RunId = runId,
            Backup = new Contracts.BackupProgress { Files = 1, BytesRead = done, TotalFiles = 2, TotalBytes = total, CountingFinished = true },
        },
    };

    /// <summary>Waits until Home shows the plan named <paramref name="name"/> and returns it.</summary>
    private static async Task<HomePlanItem> PlanAsync(TestApp app, string name)
    {
        await app.UntilAsync(() => app.Home.Plans.Any(p => p.Name == name), $"Home shows plan {name}");
        return await app.OnUi(() => app.Home.Plans.Single(p => p.Name == name));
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
        await CliAsync(service, ["plan", "create", name, source, "--repo", "laptop", .. options]);
        return source;
    }
}
