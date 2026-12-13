using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

/// <summary>
/// Switching the language while the app runs: what lives beside the window (Home's status, which the tray shows, and the
/// tray menu) builds its text again in the new language, and the window's ViewModels, which the app builds again in it,
/// let go of the session once they are replaced.
/// </summary>
public sealed class LanguageSwitchTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private static readonly ReswStrings Turkish = new(AppLanguage.Turkish);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Home_and_the_tray_menu_and_tooltip_show_the_new_language_at_once()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs");
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Home.Plans.Count == 1 && app.TrayIcon.Current is { Status: TrayStatus.NeedsAttention }, "Home and the tray know the plan");
        Assert.Equal("Shadow Backup: No backup yet", app.TrayIcon.Current!.ToolTip);
        var english = await app.OnUi(() => (app.Home.StatusText, app.Home.LastSuccessAgo, app.Home.HeroDetail, app.Home.Plans[0].StateText));

        await app.OnUi(() => app.Language.Switch(AppLanguage.Turkish));

        // The redesigned Home: the hero's status, last backup and detail, and each plan row's state.
        Assert.Equal(
            ("No backup yet", "None yet", "The Docs plan has no scheduled run. Back up now makes its first backup.", "Waiting"),
            english);
        Assert.Equal(
            ("Henüz yedek yok", "Henüz yok", "Docs planının zamanlanmış çalıştırması yok. İlk yedeği Şimdi yedekle ile alın.", "Bekliyor"),
            await app.OnUi(() => (app.Home.StatusText, app.Home.LastSuccessAgo, app.Home.HeroDetail, app.Home.Plans[0].StateText)));
        Assert.Equal(Turkish.Text("Home_LastSuccess_Never"), await app.OnUi(() => app.Home.Plans[0].LastSuccess));
        var tray = app.TrayIcon.Current!;
        Assert.Equal($"Shadow Backup: {Turkish.Text("Home_Status_FirstRun")}", tray.ToolTip);
        Assert.Equal(
            [
                Turkish.Text("Tray_Status_NeedsAttention"),
                Turkish.Text("Tray_LastBackup_Never"),
                string.Empty,
                Turkish.Text("Tray_Open"),
                string.Empty,
                Turkish.Text("Tray_BackUpNow"),
                Turkish.Text("Tray_PauseForAnHour"),
                Turkish.Text("Tray_PauseUntilTomorrow"),
                string.Empty,
                Turkish.Text("Tray_Exit"),
            ],
            tray.Menu.Select(item => item.Text));
    }

    [Fact]
    public async Task The_tray_shows_the_new_language_while_the_service_is_not_reached()
    {
        await using var app = await TestApp.StartAsync(TestApp.OptionsFor($"ShadowBackup.Tests.{Guid.NewGuid():N}") with
        {
            QueryInstalledService = () => InstalledServiceState.Stopped,
        });
        await app.UntilAsync(() => app.TrayIcon.Current is { Status: TrayStatus.Failed } && app.Session.State == ServiceConnectionState.NotRunning, "the tray says the service is not running");

        await app.OnUi(() => app.Language.Switch(AppLanguage.Turkish));

        Assert.Equal($"Shadow Backup: {Turkish.Text("Connection_NotRunning_Title")}", app.TrayIcon.Current!.ToolTip);
    }

    [Fact]
    public async Task The_window_ViewModels_once_disposed_no_longer_follow_the_session_or_toast_clicks()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs");
        await using var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.OnUi(() => app.Plans.RefreshAsync());
        await app.OnUi(() => app.Activity.RefreshAsync());
        await app.UntilAsync(() => app.Restore.Repositories.Count == 1 && app.Repositories.Repositories.Count == 1, "the window's screens have loaded");
        var replaced = await app.OnUi(() => new System.ComponentModel.INotifyPropertyChanged[]
        {
            app.Shell, app.Settings, app.Plans, app.Repositories, app.Restore, app.Activity, app.Setup,
        });
        var changes = new List<string>();
        await app.OnUi(() =>
        {
            foreach (var viewModel in replaced)
            {
                ((IDisposable)viewModel).Dispose();
                viewModel.PropertyChanged += (_, e) => changes.Add($"{viewModel.GetType().Name}.{e.PropertyName}");
            }

            app.Plans.Plans.CollectionChanged += (_, _) => changes.Add("Plans.Plans");
            app.Repositories.Repositories.CollectionChanged += (_, _) => changes.Add("Repositories.Repositories");
            app.Restore.Repositories.CollectionChanged += (_, _) => changes.Add("Restore.Repositories");
            app.Activity.Runs.CollectionChanged += (_, _) => changes.Add("Activity.Runs");
        });

        // What each of them follows: plans, repositories and runs from the feed, a toast click, the connection.
        await service.RegisterRepositoryAsync(_temp.Combine("repo2"), "usb", Password);
        await CreatePlanAsync(service, "Pictures");
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "run", "Docs")).ExitCode);
        await app.UntilAsync(() => app.Home.Plans.Count == 2 && app.Home.Repositories.Count == 2 && !app.Home.HasRuns, "Home, which lives on, follows the feed");
        await app.OnUi(() => app.Notifications.Click(new Toast("t", string.Empty, new ViewModels.AppActivation(ViewModels.PageKind.Activity).ToString())));
        await service.StopAsync();
        await app.UntilAsync(() => app.Session.State != ServiceConnectionState.Connected, "the session sees the service go");
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.Empty(await app.OnUi(() => changes.ToList()));
    }

    private async Task CreatePlanAsync(ServiceTestHost service, string name)
    {
        var source = Directory.CreateDirectory(_temp.Combine(name)).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), name);
        var result = await service.Cli().RunAsync("plan", "create", name, source, "--repo", "laptop");
        Assert.True(result.ExitCode == ExitCode.Success, result.Error);
    }
}
