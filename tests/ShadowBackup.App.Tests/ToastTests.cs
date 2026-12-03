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

    private readonly TempDirectory _temp = new();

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
        Assert.Equal("Backup of Docs failed", toast.Title);
        Assert.Equal(failed.Error, toast.Body);
        var button = Assert.Single(toast.Buttons);
        Assert.Equal("Open details", button.Text);

        await app.OnUi(() => app.Notifications.Click(button));
        await app.UntilAsync(() => app.Activity.Details?.Run?.Id == failed.Id, "the run's details open");

        Assert.Equal(PageKind.Activity, await app.OnUi(() => app.Shell.CurrentPage));
        Assert.Equal("Failed", await app.OnUi(() => app.Activity.Details!.Run.Outcome));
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
