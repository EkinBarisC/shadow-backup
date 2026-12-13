using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

/// <summary>
/// The tray icon and its menu, over the real service: the icon follows the overall status and the runs in progress, and
/// the menu backs up now, pauses all of the user's plans and resumes them, opens the window, and shows the last status.
/// </summary>
public sealed class TrayTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_tray_icon_follows_the_status_and_shows_a_run_in_progress()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.TrayIcon.Current is { Status: TrayStatus.NeedsAttention }, "the tray says nothing is protected yet");
        var before = app.TrayIcon.Current!;

        File.WriteAllText(Path.Combine(source, "held.txt"), "held");
        var run = service.Cli().RunAsync("plan", "run", "Docs");
        await gate.Reached;
        // Each state is taken as the condition saw it: the tray moves on (a plan's backup is followed by its prune).
        TrayState? running = null;
        await app.UntilAsync(() => (running = app.TrayIcon.Current) is { RunInProgress: true }, "the tray shows the run");
        gate.Release();
        Assert.Equal(ExitCode.Success, (await run).ExitCode);
        TrayState? after = null;
        await app.UntilAsync(() => (after = app.TrayIcon.Current) is { Status: TrayStatus.Protected, RunInProgress: false }, "the tray shows the plan is protected");

        Assert.Equal("Shadow Backup: No backup yet", before.ToolTip);
        Assert.Equal(
            ["Something needs attention", "Last backup: never", "", "Open Shadow Backup", "", "Back up now", "Pause for 1 hour", "Pause until tomorrow", "", "Exit"],
            before.Menu.Select(item => item.Text));
        Assert.Null(before.Menu[0].Invoke);
        Assert.Null(before.Menu[1].Invoke);
        Assert.Equal("Shadow Backup: Backing up Docs", running!.ToolTip);
        Assert.Equal(TrayStatus.Running, running.Status);
        Assert.Equal("Backing up", running.Menu[0].Text);
        Assert.Equal("Shadow Backup: You're protected", after!.ToolTip);
        Assert.Equal("Backups are up to date", after.Menu[0].Text);
        Assert.Contains(after.Menu, item => item.Text.StartsWith("Last backup: Docs, Succeeded, ", StringComparison.Ordinal) && item.Invoke is null);

        await service.StopAsync();
        await app.UntilAsync(() => app.TrayIcon.Current is { Status: TrayStatus.Failed }, "the tray shows the service is gone");
    }

    [Fact]
    public async Task While_connecting_the_icon_is_neutral_and_claims_nothing()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs");
        await CliAsync(service, "plan", "run", "Docs");
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.TrayIcon.Current is { Status: TrayStatus.Protected }, "the tray says the plan is protected");

        // The first thing the tray showed is from before the app reached the service.
        var connecting = app.TrayIcon.States[0];
        var protectedNow = app.TrayIcon.Current!;

        Assert.Equal((TrayStatus.Connecting, TrayBadge.Unknown), (connecting.Status, connecting.Badge));
        Assert.Equal(TrayBadge.None, protectedNow.Badge);
        Assert.Equal("Shadow Backup: Connecting to the Shadow Backup service…", connecting.ToolTip);
        Assert.Equal(
            ["Connecting to the Shadow Backup service…", "", "Open Shadow Backup", "", "Back up now", "Pause for 1 hour", "Pause until tomorrow", "", "Exit"],
            connecting.Menu.Select(item => item.Text));
    }

    [Fact]
    public async Task The_badge_shows_failed_when_a_plans_last_backup_failed()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        await CliAsync(service, "plan", "run", "Docs");
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.TrayIcon.Current is { Status: TrayStatus.Protected }, "the tray says the plan is protected");

        Directory.Delete(source, recursive: true);
        Assert.Equal(ExitCode.Failure, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);
        await app.UntilAsync(() => app.TrayIcon.Current is { Status: TrayStatus.Failed, RunInProgress: false }, "the badge shows the failed backup");

        Assert.Equal("Backups can't run", app.TrayIcon.Current!.Menu[0].Text);
    }

    [Fact]
    public async Task The_badge_shows_paused_while_pause_all_lasts_and_the_status_again_after_resume()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs", "--every", "1h");
        await CliAsync(service, "plan", "run", "Docs");
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.TrayIcon.Current is { Status: TrayStatus.Protected }, "the tray says the plan is protected");

        await app.OnUi(() => app.TrayIcon.Item("Pause for 1 hour").Invoke!());
        await app.UntilAsync(() => app.TrayIcon.Current is { Status: TrayStatus.Paused }, "the badge shows the pause");
        Assert.StartsWith("Paused until ", app.TrayIcon.Current!.Menu[0].Text, StringComparison.Ordinal);
        await app.OnUi(() => app.TrayIcon.Item("Resume").Invoke!());
        await app.UntilAsync(() => app.TrayIcon.Current is { Status: TrayStatus.Protected }, "the badge shows the plan is protected again");
    }

    [Fact]
    public async Task Pause_all_pauses_the_users_plans_for_an_hour_then_resumes_them_and_leaves_plans_paused_by_hand_paused()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs", "--every", "1h");
        await CreatePlanAsync(service, "Pictures", "--every", "1h");
        await CreatePlanAsync(service, "Music", "--every", "1h");
        await CliAsync(service, "plan", "pause", "Music");
        var start = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new FakeClock(start, TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service, clock: clock);
        await app.UntilAsync(() => app.Session.Live.Plans.Count == 3 && app.TrayIcon.Current?.Status is TrayStatus.NeedsAttention, "the tray knows the plans");

        await app.OnUi(() => app.TrayIcon.Item("Pause for 1 hour").Invoke!());
        var paused = await PausedAsync(service);
        await app.UntilAsync(() => app.TrayIcon.Current!.Menu.Any(i => i.Text == "Resume"), "the menu offers to resume");
        var menu = app.TrayIcon.Current!.Menu.Select(i => i.Text).ToList();
        clock.Advance(TimeSpan.FromMinutes(59));
        await Task.Delay(200, Ct);
        var after59Minutes = await PausedAsync(service);
        clock.Advance(TimeSpan.FromMinutes(1));
        await app.UntilAsync(() => app.Session.Live.Plans.Values.Count(p => p.Paused) == 1 && app.SettingsStore.Load().PausedAll is null, "the plans resume after the hour");

        Assert.Equal(["Docs", "Music", "Pictures"], paused);
        Assert.Equal(
            ["Paused until 11:00 AM", "Scheduled backups resume by themselves at that time.", "", "Open Shadow Backup", "", "Back up now", "Resume", "", "Exit"],
            menu);
        Assert.Equal(["Docs", "Music", "Pictures"], after59Minutes);
        Assert.Equal(["Music"], await PausedAsync(service));
        Assert.Null(app.SettingsStore.Load().PausedAll);
        await app.UntilAsync(() => app.TrayIcon.Current!.Menu.Any(i => i.Text == "Pause for 1 hour"), "the menu offers to pause again");
    }

    [Fact]
    public async Task Resume_from_the_menu_resumes_plans_paused_until_tomorrow_before_their_pause_ends()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs", "--every", "1h");
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.TrayIcon.Current?.Menu.Any(i => i.Text == "Pause until tomorrow" && i.Invoke is not null) == true, "the tray offers to pause");

        await app.OnUi(() => app.TrayIcon.Item("Pause until tomorrow").Invoke!());
        var paused = await PausedAsync(service);
        var until = TimeZoneInfo.ConvertTime(app.SettingsStore.Load().PausedAll!.Until, TimeZoneInfo.Local);
        await app.OnUi(() => app.TrayIcon.Item("Resume").Invoke!());

        Assert.Equal(["Docs"], paused);
        Assert.Equal(TimeSpan.Zero, until.TimeOfDay);
        Assert.Equal(DateTime.Now.Date.AddDays(1), until.Date);
        Assert.Empty(await PausedAsync(service));
        Assert.Null(app.SettingsStore.Load().PausedAll);
    }

    [Fact]
    public async Task A_pause_all_that_ended_while_the_app_was_not_running_ends_when_it_starts()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs", "--every", "1h");
        await CreatePlanAsync(service, "Music", "--every", "1h");
        await CliAsync(service, "plan", "pause", "Docs");
        await CliAsync(service, "plan", "pause", "Music");
        var docs = (await service.PlansClient().GetAsync(new GetPlanRequest { Plan = "Docs" }, cancellationToken: Ct)).Plan.Id;
        var settings = new MemorySettingsStore();
        settings.Save(new AppSettings { PausedAll = new PauseAll([docs], DateTimeOffset.UtcNow.AddMinutes(-5)) });

        await using var app = await TestApp.StartAsync(service, settings: settings);
        await app.UntilAsync(() => app.Session.Live.Plans.Values.Count(p => p.Paused) == 1 && settings.Load().PausedAll is null, "the app resumes the plan its pause paused");

        Assert.Equal(["Music"], await PausedAsync(service));
        Assert.Null(settings.Load().PausedAll);
    }
    /// <summary>The names of the paused plans, as the service says, by name.</summary>
    private static async Task<List<string>> PausedAsync(ServiceTestHost service) =>
        [.. (await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans.Where(p => p.Paused).Select(p => p.Definition.Name).Order(StringComparer.Ordinal)];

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
