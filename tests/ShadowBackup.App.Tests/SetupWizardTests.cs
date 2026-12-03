using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.App.Tests;

/// <summary>
/// The setup wizard, over the real service: destination, password, recovery key, sources, schedule and the first backup,
/// with the defaults taken everywhere a user need not decide; attaching an existing repository; a share with its
/// credentials; and when it opens at all.
/// </summary>
public sealed class SetupWizardTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task With_only_a_destination_and_a_password_chosen_the_wizard_ends_with_a_finished_first_backup()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await using var app = await TestApp.StartAsync(service);
        var documents = Folder("Documents", ("report.txt", "quarterly"));
        var pictures = Folder("Pictures", ("cat.jpg", "meow"));
        var music = Folder("Music");
        var videos = _temp.Combine("Videos");
        app.KnownFolders.Folders = [new(documents, false), new(pictures, true), new(music, false), new(videos, false)];
        var fixedDisk = Drive("D", removable: false, system: false);
        var stick = Drive("E", removable: true, system: false);
        app.Volumes.Volumes = [fixedDisk, stick];
        var wizard = app.Setup;

        await app.UntilAsync(() => wizard.IsOpen, "the wizard opens for a user without plans");
        await app.OnUi(() => wizard.RefreshDestinationsAsync());
        var destinations = await app.OnUi(() => wizard.Destinations.Select(d => (d.Root, d.IsRemovable)).ToList());
        await app.OnUi(() => wizard.SelectedDestination = wizard.Destinations.Single(d => d.Root == fixedDisk.Root));
        await app.OnUi(() => wizard.NextAsync());
        var passwordStep = await app.OnUi(() => wizard.Step);
        await app.OnUi(() => wizard.Repository.Password = Password);
        var strength = await app.OnUi(() => wizard.PasswordStrengthText);
        await app.OnUi(() => wizard.Repository.ConfirmPassword = Password);
        await app.OnUi(() => wizard.NextAsync());

        // The recovery key: shown once, and the wizard goes on only once part of it is typed back.
        var keyStep = await app.OnUi(() => (wizard.Step, wizard.CanGoBack));
        var key = await app.OnUi(() => wizard.RecoveryKey!.Key);
        var group = await app.OnUi(() => wizard.ConfirmationGroup);
        await app.OnUi(() => wizard.NextAsync());
        var unconfirmed = await app.OnUi(() => (wizard.Step, wizard.ConfirmationError));
        await app.OnUi(() => wizard.ConfirmationText = "WRONG12");
        await app.OnUi(() => wizard.NextAsync());
        var wrong = await app.OnUi(() => wizard.Step);
        await app.OnUi(() => wizard.ConfirmationText = key.Split('-')[group - 1].ToLowerInvariant());
        await app.OnUi(() => wizard.NextAsync());

        // Sources: the known folders that hold data, preselected and sized; default excludes on.
        var sourcesStep = await app.OnUi(() => wizard.Step);
        await app.UntilAsync(() => wizard.Sources.Count == 2 && wizard.Sources.All(s => s.SizeText.Length > 0), "the suggested sources are sized");
        var sources = await app.OnUi(() => wizard.Sources.Select(s => (s.Path, s.IsSelected, s.Note)).ToList());
        var excludes = await app.OnUi(() => wizard.Excludes.ToList());
        await app.OnUi(() => wizard.NextAsync());

        var schedule = await app.OnUi(() => (wizard.Step, wizard.Schedule.Value, wizard.RunOnDriveConnect));
        await app.OnUi(() => wizard.NextAsync());
        await app.UntilAsync(() => wizard.IsFinished, "the first backup ends");
        var finished = await app.OnUi(() => (wizard.Step, wizard.Outcome, wizard.OutcomeText));
        await app.OnUi(() => wizard.Close());

        Assert.Equal([(stick.Root, true), (fixedDisk.Root, false)], destinations);
        Assert.Equal(SetupStep.Password, passwordStep);
        Assert.Equal("Strong", strength);
        Assert.Equal((SetupStep.RecoveryKey, false), keyStep);
        Assert.InRange(group, 1, 8);
        Assert.Equal(SetupStep.RecoveryKey, unconfirmed.Step);
        Assert.Equal($"Type group {group} of the recovery key to show you have kept it.", unconfirmed.ConfirmationError);
        Assert.Equal(SetupStep.RecoveryKey, wrong);
        Assert.Equal(SetupStep.Sources, sourcesStep);
        Assert.Equal(
            [(documents, true, string.Empty), (pictures, true, "Synced with OneDrive: files kept only online are skipped.")],
            sources);
        Assert.Contains("node_modules", excludes);
        Assert.Contains("$RECYCLE.BIN", excludes);
        Assert.Contains("*.tmp", excludes);
        Assert.Contains("Cache", excludes);
        Assert.Equal((SetupStep.Schedule, SetupSchedule.Hourly, false), schedule);
        Assert.Equal((SetupStep.FirstBackup, RunStatus.Succeeded, "Succeeded"), finished);
        Assert.False(await app.OnUi(() => wizard.IsOpen));

        var plan = Assert.Single((await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans);
        Assert.Equal([documents, pictures], plan.Definition.Sources);
        Assert.Equal(TimeSpan.FromHours(1), Assert.Single(plan.Definition.Triggers).Interval.Every.ToTimeSpan());
        Assert.Equal(RunStatus.Succeeded, plan.LastRun.Status);
        var repository = Assert.Single((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
        Assert.Equal(Path.Combine(fixedDisk.Root, "ShadowBackup"), repository.Path);
        using (await Repository.OpenAsync(new LocalFileSystemBackend(repository.Path), Credential.FromRecoveryKey(key), Ct))
        {
        }

        // Once a plan exists, the wizard does not open again.
        await using var again = await TestApp.StartAsync(service);
        await again.UntilAsync(() => again.Session.Live.IsCurrent, "the app has the service's state");
        Assert.False(await again.OnUi(() => again.Setup.IsOpen));
    }

    /// <summary>A folder with <paramref name="files"/> (name, content).</summary>
    private string Folder(string name, params (string Name, string Content)[] files)
    {
        var path = _temp.Combine(name);
        Directory.CreateDirectory(path);
        foreach (var (file, content) in files)
        {
            File.WriteAllText(Path.Combine(path, file), content);
        }

        return path;
    }

    /// <summary>A "drive" whose root is a temp folder.</summary>
    private Volume Drive(string name, bool removable, bool system)
    {
        var root = _temp.Combine($"drive-{name}") + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        return new Volume(root, name, removable, system, 40L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024);
    }
}
