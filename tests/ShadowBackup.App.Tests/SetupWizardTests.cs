using System.Security.AccessControl;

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

        // The recovery key: shown once, and the wizard goes on only once it is marked saved and part of it is typed back.
        var keyStep = await app.OnUi(() => (wizard.Step, wizard.CanGoBack));
        await app.OnUi(() => wizard.RecoveryKey!.IsSavedAcknowledged = true);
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

    [Fact]
    public async Task A_destination_that_already_holds_a_repository_is_detected_and_attached_with_its_recovery_key()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await using var app = await TestApp.StartAsync(service);
        var drive = Drive("D", removable: false, system: false);
        app.Volumes.Volumes = [drive];
        app.KnownFolders.Folders = [new(Folder("Documents", ("a.txt", "alpha")), false)];
        string recoveryKey;
        using (var existing = await Repository.InitAsync(
            new LocalFileSystemBackend(Path.Combine(drive.Root, "ShadowBackup")), Credential.FromPassword(Password), Ct))
        {
            recoveryKey = existing.InitialRecoveryKey!.ToDisplayString();
        }

        var wizard = await OpenAsync(app);
        await app.OnUi(() => wizard.SelectedDestination = wizard.Destinations[0]);
        await app.UntilAsync(() => wizard.Repository.HasFoundRepository, "the destination check finds the repository");
        var found = await app.OnUi(() => wizard.Repository.FoundRepositoryText);
        await app.OnUi(() => wizard.NextAsync());
        var detected = await app.OnUi(() => (wizard.Step, wizard.IsExistingRepository, wizard.ExistingRepositoryNote));
        await app.OnUi(() => wizard.Repository.Password = "a new password");
        await app.OnUi(() => wizard.NextAsync());
        var wrongPassword = await app.OnUi(() => (wizard.Step, wizard.Repository.PasswordError));
        await app.OnUi(() =>
        {
            wizard.Repository.UseRecoveryKey = true;
            wizard.Repository.RecoveryKey = recoveryKey;
        });
        await app.OnUi(() => wizard.NextAsync());
        var attached = await app.OnUi(() => (wizard.Step, wizard.RecoveryKey));
        await app.UntilAsync(() => wizard.Sources.Count == 1, "the sources are suggested");
        await app.OnUi(() => wizard.Back());
        var back = await app.OnUi(() => (wizard.Step, wizard.IsExistingRepository, wizard.Repository.RecoveryKey));
        await app.OnUi(() => wizard.NextAsync());
        await app.OnUi(() => wizard.NextAsync());
        await app.OnUi(() => wizard.NextAsync());
        await app.UntilAsync(() => wizard.IsFinished, "the first backup into the attached repository ends");

        Assert.Equal(
            $"{Path.Combine(drive.Root, "ShadowBackup")} holds a repository: created {DateTimeOffset.Now.ToString("Y", System.Globalization.CultureInfo.GetCultureInfo("en-US"))}, no snapshots yet.",
            found);
        Assert.Equal(
            (SetupStep.Password, true, "This destination already holds Shadow Backup backups. Enter their password or recovery key to go on backing up into them."),
            detected);
        Assert.Equal(SetupStep.Password, wrongPassword.Step);
        Assert.StartsWith("Wrong password", wrongPassword.PasswordError, StringComparison.Ordinal);
        Assert.Equal((SetupStep.Sources, (RecoveryKeyViewModel?)null), attached);
        Assert.Equal((SetupStep.Password, true, recoveryKey), back);
        Assert.Equal(RunStatus.Succeeded, await app.OnUi(() => wizard.Outcome));
        var repository = Assert.Single((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
        Assert.Equal(Path.Combine(drive.Root, "ShadowBackup"), repository.Path);
    }

    [Fact]
    public async Task A_destination_is_too_small_by_its_real_free_space_against_the_floor_then_against_the_folders_chosen()
    {
        var space = new FixedDestinationSpace(free: 3, total: 100);
        await using var service = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            space.Replace(services);
        });
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes = [Drive("D", removable: false, system: false)];
        app.KnownFolders.Folders = [new(Folder("Documents", ("a.txt", "alpha")), false)];
        var wizard = await OpenAsync(app);

        await app.OnUi(() => wizard.SelectedDestination = wizard.Destinations[0]);
        await app.UntilAsync(() => wizard.Repository.TooSmallText.Length > 0, "the destination check measures the space");
        var beforeSources = await app.OnUi(() => wizard.Repository.TooSmallText);
        await app.OnUi(() => wizard.NextAsync());
        await app.OnUi(() =>
        {
            wizard.Repository.Password = Password;
            wizard.Repository.ConfirmPassword = Password;
        });
        await app.OnUi(() => wizard.NextAsync());
        await ConfirmRecoveryKeyAsync(app);
        await app.UntilAsync(() => wizard.Sources.Count == 1 && wizard.Sources[0].SizeText.Length > 0, "the source is sized");

        Assert.Equal("Too small: only 3 bytes free. The first backup may not fit.", beforeSources);
        Assert.Equal("Too small: only 3 bytes free for 5 bytes of files. The first backup may not fit.", await app.OnUi(() => wizard.Repository.TooSmallText));
    }

    [Fact]
    public async Task Going_back_keeps_every_value_entered()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await using var app = await TestApp.StartAsync(service);
        var drive = Drive("D", removable: false, system: false);
        app.Volumes.Volumes = [drive];
        var documents = Folder("Documents", ("a.txt", "alpha"));
        var desktop = Folder("Desktop", ("b.txt", "beta"));
        var projects = Folder("Projects", ("c.txt", "gamma"));
        app.KnownFolders.Folders = [new(documents, false), new(desktop, false)];
        app.Pickers.NextFolders.Enqueue(projects);
        var wizard = await OpenAsync(app);

        // Destination: a share path typed, then a drive chosen after all.
        await app.OnUi(() =>
        {
            wizard.UseShare = true;
            wizard.SharePath = @"\\nas\backups";
            wizard.Repository.ShareUserName = @"nas\me";
            wizard.Repository.SharePassword = "share secret";
        });
        await app.OnUi(() => wizard.NextAsync());
        await app.OnUi(() => wizard.Repository.Password = "typed before going back");
        await app.OnUi(() => wizard.Back());
        var destination = await app.OnUi(() => (wizard.Step, wizard.UseShare, wizard.SharePath, wizard.Repository.ShareUserName, wizard.Repository.SharePassword));
        await app.OnUi(() => wizard.SelectedDestination = wizard.Destinations[0]);
        await app.OnUi(() => wizard.NextAsync());
        var password = await app.OnUi(() => wizard.Repository.Password);
        await app.OnUi(() =>
        {
            wizard.Repository.Password = Password;
            wizard.Repository.ConfirmPassword = Password;
        });
        await app.OnUi(() => wizard.NextAsync());
        await ConfirmRecoveryKeyAsync(app);

        // Sources and schedule: changed, then back and forth.
        await app.UntilAsync(() => wizard.Sources.Count == 2, "the sources are suggested");
        await app.OnUi(() => wizard.AddSourceAsync());
        await app.OnUi(() =>
        {
            wizard.Sources.Single(s => s.Path == desktop).IsSelected = false;
            wizard.ExcludePresetChoices.Single(p => p.Key == ExcludePresets.NodeModules).IsSelected = false;
            wizard.CustomExcludes = "*.iso";
        });
        await app.OnUi(() => wizard.NextAsync());
        await app.OnUi(() =>
        {
            wizard.Schedule = wizard.ScheduleChoices.Single(c => c.Value == SetupSchedule.Daily);
            wizard.Back();
        });
        var sources = await app.OnUi(() => (wizard.Step, wizard.Sources.Select(s => (s.Path, s.IsSelected)).ToList(), wizard.Excludes.ToList()));
        await app.OnUi(() => wizard.Back());
        var keyStep = await app.OnUi(() => (wizard.Step, wizard.ConfirmationText.Length > 0, wizard.CanGoBack));
        await app.OnUi(() => wizard.NextAsync());
        await app.OnUi(() => wizard.NextAsync());
        var schedule = await app.OnUi(() => (wizard.Step, wizard.Schedule.Value));
        await app.OnUi(() => wizard.NextAsync());
        await app.UntilAsync(() => wizard.IsFinished, "the first backup ends");

        Assert.Equal((SetupStep.Destination, true, @"\\nas\backups", @"nas\me", "share secret"), destination);
        Assert.Equal("typed before going back", password);
        Assert.Equal(SetupStep.Sources, sources.Item1);
        Assert.Equal([(documents, true), (desktop, false), (projects, true)], sources.Item2);
        Assert.DoesNotContain("node_modules", sources.Item3);
        Assert.Contains("*.iso", sources.Item3);
        Assert.Equal((SetupStep.RecoveryKey, true, false), keyStep);
        Assert.Equal((SetupStep.Schedule, SetupSchedule.Daily), schedule);
        var plan = Assert.Single((await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans);
        Assert.Equal([documents, projects], plan.Definition.Sources);
        Assert.Contains("*.iso", plan.Definition.Excludes);
        Assert.Equal(12u * 60, Assert.Single(plan.Definition.Triggers).Daily.MinuteOfDay);
    }

    [Fact]
    public async Task A_removable_disk_comes_first_and_gets_drive_connect_and_daily_and_the_system_disk_is_flagged()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await using var app = await TestApp.StartAsync(service);
        var system = Drive("C", removable: false, system: true);
        var stick = Drive("F", removable: true, system: false);
        app.Volumes.Volumes = [system, stick];
        app.KnownFolders.Folders = [new(Folder("Documents", ("a.txt", "alpha")), false)];
        var wizard = await OpenAsync(app);

        var listed = await app.OnUi(() => wizard.Destinations.Select(d => (d.Title, d.FreeText, d.KindText, d.Warning)).ToList());
        await app.OnUi(() => wizard.SelectedDestination = wizard.Destinations.Single(d => d.IsRemovable));
        await app.OnUi(() => wizard.NextAsync());
        await app.OnUi(() =>
        {
            wizard.Repository.Password = Password;
            wizard.Repository.ConfirmPassword = Password;
        });
        await app.OnUi(() => wizard.NextAsync());
        await ConfirmRecoveryKeyAsync(app);
        await app.UntilAsync(() => wizard.Sources.Count == 1, "the sources are suggested");
        await app.OnUi(() => wizard.NextAsync());
        var schedule = await app.OnUi(() => (wizard.Schedule.Value, wizard.CanRunOnDriveConnect, wizard.RunOnDriveConnect, wizard.ScheduleNote));
        var cards = await app.OnUi(() => (wizard.IsDaily, wizard.IsHourly, wizard.DailyDescription, wizard.HourlyDescription));
        await app.OnUi(() => wizard.IsHourly = true);
        var hourly = await app.OnUi(() => (wizard.Schedule.Value, wizard.IsDaily));
        await app.OnUi(() => wizard.IsDaily = true);
        await app.OnUi(() => wizard.NextAsync());
        await app.UntilAsync(() => wizard.IsFinished, "the first backup ends");

        Assert.Equal(
            [
                ($"F ({stick.Root.TrimEnd('\\')})", "40.0 GB free of 100.0 GB", "Removable disk", string.Empty),
                ($"C ({system.Root.TrimEnd('\\')})", "40.0 GB free of 100.0 GB", "Disk in this PC",
                    "Windows runs from this disk, and your files are probably on it too. A backup on the same disk doesn't protect you if this disk fails: choose another disk if you can."),
            ],
            listed);
        Assert.Equal(
            (SetupSchedule.Daily, true, true, "This disk comes and goes: backups run when you connect it, and every day while it is connected."),
            schedule);
        Assert.Equal(
            (true, false, "The disk gets plugged in and out: backups run when it's connected, and every day while it stays connected.",
                "Suits a destination that is always connected. The backup is never more than an hour old."),
            cards);
        Assert.Equal((SetupSchedule.Hourly, false), hourly);
        var plan = Assert.Single((await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans);
        Assert.Equal(
            [PlanTrigger.KindOneofCase.Daily, PlanTrigger.KindOneofCase.DriveConnect],
            plan.Definition.Triggers.Select(t => t.KindCase).Order());
    }

    [Fact]
    public async Task The_first_backup_shows_live_progress_and_goes_on_after_the_wizard_is_closed()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes = [Drive("D", removable: false, system: false)];
        var documents = Folder("Documents", ("a.txt", "alpha"), ("held.txt", "held"));
        app.KnownFolders.Folders = [new(documents, false)];
        var wizard = await OpenAsync(app);
        await app.OnUi(() => wizard.SelectedDestination = wizard.Destinations[0]);
        await app.OnUi(() => wizard.NextAsync());
        await app.OnUi(() =>
        {
            wizard.Repository.Password = Password;
            wizard.Repository.ConfirmPassword = Password;
        });
        await app.OnUi(() => wizard.NextAsync());
        await ConfirmRecoveryKeyAsync(app);
        await app.UntilAsync(() => wizard.Sources.Count == 1, "the sources are suggested");
        await app.OnUi(() => wizard.NextAsync());

        await app.OnUi(() => wizard.NextAsync());
        await gate.Reached;
        await app.UntilAsync(() => wizard.CurrentPath.Length > 0, "the wizard shows the backup's progress");
        var live = await app.OnUi(() => (wizard.Step, wizard.IsBackingUp, wizard.IsFinished, wizard.FilesText, wizard.BytesText, wizard.CurrentPath));
        var metrics = await app.OnUi(() => (wizard.FilesValue, wizard.ReadValue));
        await app.OnUi(() => wizard.Close());
        gate.Release();
        await app.UntilAsync(() => wizard.IsFinished, "the backup ends after the wizard closed");

        Assert.Equal((SetupStep.FirstBackup, true, false), (live.Step, live.IsBackingUp, live.IsFinished));
        Assert.Matches(@"^\d+ files?$", live.FilesText);
        Assert.Matches(@"^([\d,]+ bytes|\d+\.\d KB) read$", live.BytesText);
        Assert.StartsWith(documents, live.CurrentPath, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(@"^\d+$", metrics.FilesValue);
        Assert.Matches(@"^([\d,]+ bytes|\d+\.\d KB)$", metrics.ReadValue);
        Assert.False(await app.OnUi(() => wizard.IsOpen));
        Assert.Equal(RunStatus.Succeeded, await app.OnUi(() => wizard.Outcome));
        var plan = Assert.Single((await service.PlansClient().ListAsync(new ListPlansRequest(), cancellationToken: Ct)).Plans);
        Assert.Equal(RunStatus.Succeeded, plan.LastRun.Status);
    }

    [Fact]
    public async Task Test_connection_on_the_wizards_share_says_why_it_cannot_be_reached()
    {
        var unc = LoopbackShare.UncPathOf(_temp.Combine("pc"));
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);
        var wizard = await OpenAsync(app);

        await app.OnUi(() =>
        {
            wizard.UseShare = true;
            wizard.SharePath = unc;
            wizard.Repository.ShareUserName = $"no-such-user-{Guid.NewGuid():N}"[..20];
            wizard.Repository.SharePassword = "wrong";
        });
        await app.OnUi(() => wizard.Repository.TestConnectionCommand.ExecuteAsync(null));

        Assert.Equal($"{unc}: the share did not accept the user name and password.", await app.OnUi(() => wizard.Repository.ConnectionResult));
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
    }

    [Fact]
    public async Task A_share_with_its_credentials_is_the_destination_of_a_first_backup_scheduled_hourly()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        using var account = LocalTestAccount.Create();
        var folder = _temp.Combine("share");
        Directory.CreateDirectory(folder);
        var security = new DirectoryInfo(folder).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            account.Sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(folder).SetAccessControl(security);
        var share = $"sb-wiz-{Guid.NewGuid():N}"[..20];
        Assert.SkipUnless(LoopbackShare.TryCreateShare(share, folder), "'net share' could not create a loopback share.");
        try
        {
            await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
            await using var app = await TestApp.StartAsync(service);
            app.KnownFolders.Folders = [new(Folder("Documents", ("a.txt", "alpha")), false)];
            var path = $@"\\{LoopbackShare.Servers.AppSetupWizard}\{share}\pc";
            var wizard = await OpenAsync(app);

            await app.OnUi(() =>
            {
                wizard.UseShare = true;
                wizard.SharePath = path;
                wizard.Repository.ShareUserName = $@"{Environment.MachineName}\{account.Name}";
                wizard.Repository.SharePassword = account.Password;
            });
            await app.OnUi(() => wizard.NextAsync());
            await app.OnUi(() =>
            {
                wizard.Repository.Password = Password;
                wizard.Repository.ConfirmPassword = Password;
            });
            await app.OnUi(() => wizard.NextAsync());
            Assert.Equal(string.Empty, await app.OnUi(() => wizard.ErrorMessage + wizard.DestinationError + wizard.Repository.PasswordError));
            await ConfirmRecoveryKeyAsync(app);
            await app.UntilAsync(() => wizard.Sources.Count == 1, "the sources are suggested");
            await app.OnUi(() => wizard.NextAsync());
            var schedule = await app.OnUi(() => (wizard.Schedule.Value, wizard.CanRunOnDriveConnect, wizard.RunOnDriveConnect));
            await app.OnUi(() => wizard.NextAsync());
            await app.UntilAsync(() => wizard.IsFinished, "the first backup to the share ends");

            Assert.Equal((SetupSchedule.Hourly, false, false), schedule);
            Assert.Equal(RunStatus.Succeeded, await app.OnUi(() => wizard.Outcome));
            var repository = Assert.Single((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
            Assert.Equal((DestinationKind.Smb, true), (repository.DestinationKind, repository.HasShareCredential));
            Assert.True(File.Exists(Path.Combine(folder, "pc", "config")));
        }
        finally
        {
            LoopbackShare.DeleteShare(share);
        }
    }

    [Fact]
    public async Task The_recovery_key_step_goes_on_only_once_the_key_is_marked_saved_and_its_highlighted_group_is_typed_back()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes = [Drive("D", removable: false, system: false)];
        app.KnownFolders.Folders = [new(Folder("Documents", ("a.txt", "alpha")), false)];
        var wizard = await OpenAsync(app);
        await app.OnUi(() => wizard.SelectedDestination = wizard.Destinations[0]);
        await app.OnUi(() => wizard.NextAsync());
        await app.OnUi(() =>
        {
            wizard.Repository.Password = Password;
            wizard.Repository.ConfirmPassword = Password;
        });
        await app.OnUi(() => wizard.NextAsync());

        var shown = await app.OnUi(() => (wizard.Step, wizard.CanGoNext, wizard.RecoveryKey!.CopyText));
        var group = await app.OnUi(() => wizard.ConfirmationGroup);
        var tiles = await app.OnUi(() => wizard.RecoveryKey!.Tiles.Select(t => (t.Text, t.IsHighlighted)).ToList());
        var key = await app.OnUi(() => wizard.RecoveryKey!.Key);
        await app.OnUi(() => wizard.RecoveryKey!.Copy());
        var copied = await app.OnUi(() => wizard.RecoveryKey!.CopyText);
        await app.OnUi(() => wizard.ConfirmationText = key.Split('-')[group - 1]);
        await app.OnUi(() => wizard.NextAsync());
        var unacknowledged = await app.OnUi(() => (wizard.Step, wizard.CanGoNext));
        await app.OnUi(() => wizard.RecoveryKey!.IsSavedAcknowledged = true);
        var acknowledged = await app.OnUi(() => wizard.CanGoNext);
        await app.OnUi(() => wizard.NextAsync());

        Assert.Equal((SetupStep.RecoveryKey, false, "Copy"), shown);
        Assert.Equal(key.Split('-').Select((text, i) => (text, i + 1 == group)), tiles);
        Assert.Equal("Copied", copied);
        Assert.Equal((SetupStep.RecoveryKey, false), unacknowledged);
        Assert.True(acknowledged);
        Assert.Equal(SetupStep.Sources, await app.OnUi(() => wizard.Step));
    }

    [Fact]
    public async Task The_step_rail_marks_finished_current_and_coming_steps_and_sums_up_each_finished_one()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await using var app = await TestApp.StartAsync(service);
        var drive = Drive("D", removable: false, system: false);
        app.Volumes.Volumes = [drive];
        app.KnownFolders.Folders = [new(Folder("Documents", ("a.txt", "alpha")), false), new(Folder("Pictures", ("b.jpg", "beta!")), false)];
        var wizard = await OpenAsync(app);

        var first = await app.OnUi(() => (wizard.StepNumberText, wizard.StepLead, wizard.NextText, Rail(wizard)));
        await app.OnUi(() => wizard.SelectedDestination = wizard.Destinations[0]);
        await app.OnUi(() => wizard.NextAsync());
        await app.OnUi(() =>
        {
            wizard.Repository.Password = Password;
            wizard.Repository.ConfirmPassword = Password;
        });
        await app.OnUi(() => wizard.NextAsync());
        await ConfirmRecoveryKeyAsync(app);
        await app.UntilAsync(() => wizard.Sources.Count == 2 && wizard.Sources.All(s => s.SizeText.Length > 0), "the suggested sources are sized");
        await app.OnUi(() => wizard.Sources[1].IsSelected = false);
        var oneFolder = await app.OnUi(() => wizard.SourcesTotalText);
        await app.OnUi(() => wizard.Sources[1].IsSelected = true);
        await app.OnUi(() => wizard.NextAsync());
        var schedule = await app.OnUi(() => (wizard.StepNumberText, wizard.NextText, Rail(wizard)));
        await app.OnUi(() => wizard.NextAsync());
        var backup = await app.OnUi(() => (wizard.StepNumberText, wizard.NextText, wizard.CanGoBack));

        var driveTitle = $"D ({drive.Root.TrimEnd('\\')})";
        Assert.Equal(
            ("Step 1 of 6", "A disk separate from your files keeps the backup safe even if the PC breaks.", "Next"),
            (first.StepNumberText, first.StepLead, first.NextText));
        Assert.Equal(
            [
                (1, "Where backups go", SetupStepState.Current, string.Empty),
                (2, "Password", SetupStepState.Coming, string.Empty),
                (3, "Recovery key", SetupStepState.Coming, string.Empty),
                (4, "Folders", SetupStepState.Coming, string.Empty),
                (5, "Schedule", SetupStepState.Coming, string.Empty),
                (6, "First backup", SetupStepState.Coming, string.Empty),
            ],
            first.Item4);
        Assert.Equal("1 folder, 5 bytes", oneFolder);
        Assert.Equal(("Step 5 of 6", "Start backup"), (schedule.StepNumberText, schedule.NextText));
        Assert.Equal(
            [
                (1, "Where backups go", SetupStepState.Done, driveTitle),
                (2, "Password", SetupStepState.Done, "Strong"),
                (3, "Recovery key", SetupStepState.Done, "Saved"),
                (4, "Folders", SetupStepState.Done, "2 folders, 10 bytes"),
                (5, "Schedule", SetupStepState.Current, string.Empty),
                (6, "First backup", SetupStepState.Coming, string.Empty),
            ],
            schedule.Item3);
        Assert.Equal(("Step 6 of 6", "Close", false), backup);
        await app.UntilAsync(() => wizard.IsFinished, "the first backup ends");
        var finished = await app.OnUi(() => Rail(wizard));
        Assert.Equal((5, "Schedule", SetupStepState.Done, "Every hour"), finished[4]);
        Assert.Equal((6, "First backup", SetupStepState.Current, string.Empty), finished[5]);

        static List<(int Number, string Name, SetupStepState State, string Decision)> Rail(SetupWizardViewModel wizard) =>
            [.. wizard.Steps.Select(s => (s.Number, s.Name, s.State, s.Decision))];
    }

    [Fact]
    public async Task Each_drive_says_how_well_a_backup_on_it_protects_and_how_full_it_is()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes =
        [
            Drive("C", removable: false, system: true, freeGb: 10),
            Drive("D", removable: false, system: false),
            Drive("E", removable: true, system: false),
        ];
        var wizard = await OpenAsync(app);

        var listed = await app.OnUi(() => wizard.Destinations.Select(d => (d.Advice, d.AdviceKind, d.UsedPercent, d.IsNearlyFull)).ToList());

        Assert.Equal(
            [
                ("Removable disk. Recommended: a disk separate from your files.", DestinationAdvice.Good, 60d, false),
                ("A disk in this PC. If the PC is lost, the backup is lost too.", DestinationAdvice.Neutral, 60d, false),
                ("Windows runs from this disk, and your files are probably on it too. A backup on the same disk doesn't protect you if this disk fails: choose another disk if you can.",
                    DestinationAdvice.Risky, 90d, true),
            ],
            listed);
    }

    [Fact]
    public async Task The_password_step_says_how_strong_the_password_is_and_whether_both_fields_match()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes = [Drive("D", removable: false, system: false)];
        var wizard = await OpenAsync(app);
        await app.OnUi(() => wizard.SelectedDestination = wizard.Destinations[0]);
        await app.OnUi(() => wizard.NextAsync());

        await app.OnUi(() => wizard.Repository.Password = "short");
        var weak = await app.OnUi(() => (wizard.PasswordCheckText, wizard.PasswordsMatch));
        await app.OnUi(() => wizard.Repository.Password = Password);
        await app.OnUi(() => wizard.Repository.ConfirmPassword = "correct horse");
        var differ = await app.OnUi(() => (wizard.PasswordCheckText, wizard.PasswordsMatch));
        await app.OnUi(() => wizard.Repository.ConfirmPassword = Password);
        var match = await app.OnUi(() => (wizard.PasswordCheckText, wizard.PasswordsMatch));

        Assert.Equal(("Weak", false), weak);
        Assert.Equal(("Strong · the two fields differ", false), differ);
        Assert.Equal(("Strong · both fields match", true), match);
    }

    [Fact]
    public async Task The_wizard_does_not_open_for_a_user_who_has_a_plan()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var source = Folder("Docs", ("a.txt", "alpha"));
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Docs", source, "--repo", "laptop")).ExitCode);
        await using var app = await TestApp.StartAsync(service);

        await app.UntilAsync(() => app.Session.Live.IsCurrent, "the app has the service's state");

        Assert.False(await app.OnUi(() => app.Setup.IsOpen));
    }

    [Fact]
    public async Task On_a_first_start_without_the_service_the_wizard_opens_and_explains_the_setup_problem()
    {
        var pipe = $"ShadowBackup.Tests.{Guid.NewGuid():N}";
        await using var app = await TestApp.StartAsync(TestApp.OptionsFor(pipe) with
        {
            QueryInstalledService = () => InstalledServiceState.NotInstalled,
        });

        await app.UntilAsync(() => app.Setup.IsOpen, "the wizard opens to explain the setup problem");

        Assert.Equal(
            (true, "The Shadow Backup service is not installed"),
            await app.OnUi(() => (app.Setup.HasSetupProblem, app.Setup.SetupProblemTitle)));
        Assert.Contains("Install Shadow Backup again", await app.OnUi(() => app.Setup.SetupProblemGuidance), StringComparison.Ordinal);

        // Closed, it stays closed while the session goes on retrying.
        await app.OnUi(() => app.Setup.Close());
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        Assert.False(await app.OnUi(() => app.Setup.IsOpen));
    }

    private static async Task<SetupWizardViewModel> OpenAsync(TestApp app)
    {
        await app.UntilAsync(() => app.Setup.IsOpen, "the wizard opens for a user without plans");
        await app.OnUi(() => app.Setup.RefreshDestinationsAsync());
        return app.Setup;
    }

    /// <summary>Marks the recovery key saved, types back the group the wizard asks for, and goes on.</summary>
    private static async Task ConfirmRecoveryKeyAsync(TestApp app)
    {
        await app.OnUi(() => app.Setup.RecoveryKey!.IsSavedAcknowledged = true);
        await app.OnUi(() => app.Setup.ConfirmationText = app.Setup.RecoveryKey!.Key.Split('-')[app.Setup.ConfirmationGroup - 1]);
        await app.OnUi(() => app.Setup.NextAsync());
        Assert.Equal(SetupStep.Sources, await app.OnUi(() => app.Setup.Step));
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
    private Volume Drive(string name, bool removable, bool system, long freeGb = 40)
    {
        var root = _temp.Combine($"drive-{name}") + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        return new Volume(root, name, removable, system, freeGb * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024);
    }
}
