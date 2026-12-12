using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

/// <summary>
/// Toasts from the service's event feed, over the real service: problems with runs (with a button that opens the run's
/// details), stale-protection reminders on the app's clock, "safe to unplug" after a drive-connect backup, and the
/// user's notification preferences.
/// </summary>
public sealed class ToastTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    // Monday 1 June 2026, 10:00 UTC.
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    /// <summary>The volume the temp folders (and so the test repositories) live on.</summary>
    private Guid Destination => ShadowBackup.Windows.VolumeLocation.VolumeIdOf(Path.GetPathRoot(_temp.Path)!)!.Value;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task A_failed_run_raises_a_toast_whose_button_opens_the_run_details()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Session.Live.IsCurrent, "the app follows the feed");

        Directory.Delete(source, recursive: true);
        Assert.Equal(ExitCode.Failure, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);
        await app.UntilAsync(() => app.Notifications.Shown.Count > 0, "a toast is shown");

        var toast = Assert.Single(app.Notifications.Shown);
        var failed = (await service.RunsClient().ListAsync(new ListRunsRequest { Limit = 1 }, cancellationToken: TestContext.Current.CancellationToken)).Runs[0];
        Assert.Equal(RunStatus.Failed, failed.Status);
        Assert.Equal("Backup failed", toast.Title);
        // The error carries its code: the toast says it in the app's words, not the service's English.
        Assert.Equal(ServiceMessageCodes.SourceMissing, failed.ErrorCode);
        Assert.Equal($"Docs · No folder or file exists at '{source}'.", toast.Body);
        var button = Assert.Single(toast.Buttons);
        Assert.Equal("Details", button.Text);

        await app.OnUi(() => app.Notifications.Click(button));
        await app.UntilAsync(() => app.Activity.Details?.Run?.Id == failed.Id, "the run's details open");

        Assert.Equal(PageKind.Activity, await app.OnUi(() => app.Shell.CurrentPage));
        Assert.Equal("Failed", await app.OnUi(() => app.Activity.Details!.Run.Outcome));
    }

    [Fact]
    public async Task A_plan_without_a_successful_backup_for_7_days_is_reminded_of_once_a_day()
    {
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service.Host, "Docs");
        await CliAsync(service.Host, "plan", "run", "Docs");
        var clock = new FakeClock(June1, TimeZoneInfo.Utc);
        await using var app = await TestApp.StartAsync(service.Host, clock: clock);
        await app.UntilAsync(() => app.Session.Live.Plans.Values.Any(p => p.LastSucceededAt is not null), "the app knows the plan's backup");

        clock.Advance(TimeSpan.FromDays(6));
        clock.Advance(TimeSpan.FromHours(23));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        var after6Days = app.Notifications.Shown.Count;
        clock.Advance(TimeSpan.FromHours(1));
        await app.UntilAsync(() => app.Notifications.Shown.Count == 1, "the plan is reminded of after 7 days");
        clock.Advance(TimeSpan.FromHours(1));
        clock.Advance(TimeSpan.FromHours(12));
        clock.Advance(TimeSpan.FromHours(1));
        await app.UntilAsync(() => app.Notifications.Shown.Count == 2, "the plan is reminded of again the next day");
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.Equal(0, after6Days);
        var reminders = app.Notifications.Shown;
        Assert.Equal(2, reminders.Count);
        Assert.Equal("Docs hasn't been backed up for 7 days", reminders[0].Title);
        Assert.StartsWith("The last successful backup was ", reminders[0].Body, StringComparison.Ordinal);
        Assert.Equal("Docs hasn't been backed up for 7 days", reminders[1].Title);
        Assert.Equal(new AppActivation(PageKind.Home).ToString(), reminders[0].Activation);
    }

    [Fact]
    public async Task Connecting_the_backup_drive_says_its_backup_started_and_then_that_it_is_safe_to_unplug()
    {
        await using var service = await ScheduledService.StartAsync(June1, TimeZoneInfo.Utc);
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service.Host, "Docs", "--on-drive-connect");
        await using var app = await TestApp.StartAsync(service.Host, clock: new FakeClock(June1, TimeZoneInfo.Utc));
        await app.UntilAsync(() => app.Session.Live.Plans.Count == 1, "the app knows the plan");

        await service.ActAsync(() => service.Events.ConnectVolume(Destination));
        await app.UntilAsync(() => app.Notifications.Shown.Count == 2, "the drive's backup started and ended");
        var runs = await service.AllRunsAsync();
        await Task.Delay(200, TestContext.Current.CancellationToken);

        var toasts = app.Notifications.Shown;
        Assert.Equal(2, toasts.Count);
        Assert.Equal("Backing up to laptop", toasts[0].Title);
        Assert.Equal("Docs · The backup started because the drive was connected. Keep it plugged in until it's safe to unplug.", toasts[0].Body);
        Assert.Equal("laptop is safe to unplug", toasts[1].Title);
        Assert.Equal("The backup finished and nothing else is using the drive.", toasts[1].Body);

        // Only once the plan's retention forget after the backup ended too.
        Assert.Equal([RunKind.Backup, RunKind.Forget], runs.Select(r => r.Kind).Order());
        Assert.All(runs, run => Assert.NotEqual(RunStatus.Running, run.Status));
    }

    [Fact]
    public async Task Notification_preferences_in_Settings_silence_problems_and_can_ask_for_routine_successes()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = await CreatePlanAsync(service, "Docs");
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Session.Live.IsCurrent, "the app follows the feed");
        var defaults = await app.OnUi(() => (
            app.Settings.NotifyRunProblems, app.Settings.NotifyRunSucceeded, app.Settings.NotifyStaleProtection,
            app.Settings.StaleProtectionDays, app.Settings.NotifyDriveBackups));

        // Routine successes are quiet by default.
        await CliAsync(service, "plan", "run", "Docs");
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.Protected, "the backup ended");
        await app.OnUi(() =>
        {
            app.Settings.NotifyRunProblems = false;
            app.Settings.NotifyRunSucceeded = true;
        });
        Directory.Delete(source, recursive: true);
        Assert.Equal(ExitCode.Failure, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);
        await app.UntilAsync(() => app.Home.Status == ProtectionStatus.NeedsAttention, "the failed backup ended");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "again");
        await CliAsync(service, "plan", "run", "Docs");
        await app.UntilAsync(() => app.Notifications.Shown.Count > 0, "the success is announced");
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.Equal((true, false, true, 7.0, true), defaults);
        var toast = Assert.Single(app.Notifications.Shown);
        Assert.Equal("Backup finished", toast.Title);
        Assert.StartsWith("Docs · ", toast.Body, StringComparison.Ordinal);
        Assert.Equal(new NotificationPreferences { RunProblems = false, RunSucceeded = true }, app.SettingsStore.Load().Notifications);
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
