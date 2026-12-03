using System.IO.Compression;

using ShadowBackup.App.Tests.Harness;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

public sealed class DiagnosticsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Creating_a_bundle_shows_its_file_list_before_saving_and_the_saved_zip_holds_the_app_logs()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        const string appLogLine = """{"@t":"2026-12-03T10:00:00Z","@mt":"App started"}""";
        File.WriteAllText(Path.Combine(app.AppLogsDirectory, "app-20261203.log"), appLogLine);
        var target = Path.Combine(_temp.Path, "bundle.zip");
        app.SaveFilePicker.NextSaveFile = target;

        await app.OnUi(() => app.Diagnostics.CreateCommand.Execute(null));
        await app.UntilAsync(() => app.Diagnostics.Files.Count > 0, "the bundle's files are listed");

        // Nothing is saved, and no picker asked, until the user has seen what the bundle holds.
        var files = await app.OnUi(() => app.Diagnostics.Files.ToList());
        Assert.Contains("environment.json", files);
        Assert.Contains("runs.json", files);
        Assert.Contains("app-logs/app-20261203.log", files);
        Assert.Equal(Elevation.IsElevated, files.Any(f => f.StartsWith("logs/service-", StringComparison.Ordinal)));
        Assert.Empty(app.SaveFilePicker.SuggestedSaveFileNames);
        Assert.False(File.Exists(target));
        Assert.Equal(
            "The bundle holds the files below. It contains no file contents, passwords or keys.",
            await app.OnUi(() => app.Diagnostics.Status));

        await app.OnUi(() => app.Diagnostics.SaveCommand.Execute(null));
        await app.UntilAsync(() => app.Diagnostics.Status == $"Saved the diagnostics bundle to {target}", "the bundle is saved");

        Assert.Matches(@"^shadow-backup-diagnostics-\d{8}-\d{6}\.zip$", Assert.Single(app.SaveFilePicker.SuggestedSaveFileNames));
        using var saved = ZipFile.OpenRead(target);
        Assert.Equal(files.Order(StringComparer.Ordinal), saved.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        using var reader = new StreamReader(saved.GetEntry("app-logs/app-20261203.log")!.Open());
        Assert.Equal(appLogLine, await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cancelling_the_save_picker_saves_nothing_and_keeps_the_bundle_ready()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.OnUi(() => app.Diagnostics.CreateCommand.Execute(null));
        await app.UntilAsync(() => app.Diagnostics.Files.Count > 0, "the bundle's files are listed");
        app.SaveFilePicker.NextSaveFile = null;

        await app.OnUi(() => app.Diagnostics.SaveCommand.Execute(null));
        await app.UntilAsync(() => app.SaveFilePicker.SuggestedSaveFileNames.Count == 1, "the picker was shown");

        Assert.True(await app.OnUi(() => app.Diagnostics.SaveCommand.CanExecute(null)));
        Assert.NotEmpty(await app.OnUi(() => app.Diagnostics.Files.ToList()));
    }

    [Fact]
    public async Task Without_the_service_the_bundle_is_not_created_and_the_reason_is_shown()
    {
        await using var app = await TestApp.StartAsync(TestApp.OptionsFor($"ShadowBackup.Tests.{Guid.NewGuid():N}") with
        {
            QueryInstalledService = () => InstalledServiceState.Stopped,
        });
        await app.UntilStateAsync(ServiceConnectionState.NotRunning);

        await app.OnUi(() => app.Diagnostics.CreateCommand.Execute(null));
        await app.UntilAsync(() => app.Diagnostics.Status.Length > 0, "a reason is shown");

        Assert.Equal(
            "The diagnostics bundle needs the service: The Shadow Backup service is not running",
            await app.OnUi(() => app.Diagnostics.Status));
        Assert.Empty(await app.OnUi(() => app.Diagnostics.Files.ToList()));
        Assert.False(await app.OnUi(() => app.Diagnostics.SaveCommand.CanExecute(null)));
    }
}
