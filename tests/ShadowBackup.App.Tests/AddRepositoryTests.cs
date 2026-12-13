using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Storage;

namespace ShadowBackup.App.Tests;

/// <summary>
/// Add repository, over the real service with scripted drives: the drive list (label, free and total space, a drive
/// too small, a drive already holding a repository of this PC), the summary beside the form, and the choice when the
/// destination already holds a repository: connect to it, or create a new repository beside it.
/// </summary>
public sealed class AddRepositoryTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const long GB = 1024L * 1024 * 1024;

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_connected_drives_are_listed_with_free_space_and_a_drive_too_small_or_already_holding_a_repository_is_flagged()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var taken = Drive("D", "Data", removable: false, free: 700 * GB, total: 1024 * GB);
        var existing = Path.Combine(taken.Root, "ShadowBackup");
        await service.RegisterRepositoryAsync(existing, "desk", Password);
        var disk = Drive("E", "Backup disk", removable: true, free: 1536 * GB, total: 2048 * GB);
        var card = Drive("F", "SD card", removable: true, free: 8 * GB, total: 64 * GB);
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes = [taken, disk, card];
        await app.UntilAsync(() => app.Session.Live.Repositories.Count == 1, "the app knows the registered repository");

        var form = await StartAddAsync(app);
        await app.UntilAsync(() => form.Drives.Count == 3, "the connected drives are listed");
        var drives = await app.OnUi(() => form.Drives.Select(d => (d.Root, d.Label, d.FreeText, d.IsTooSmall, d.HoldsRepository, d.IsSelectable)).ToList());
        var notes = await app.OnUi(() => form.Drives.Select(d => d.Note).ToList());

        Assert.Equal(
            [
                (taken.Root, "Data", "700.0 GB free of 1.0 TB", false, true, false),
                (disk.Root, "Backup disk", "1.5 TB free of 2.0 TB", false, false, true),
                (card.Root, "SD card", "8.0 GB free of 64.0 GB", true, false, true),
            ],
            drives);
        Assert.Equal(
            [
                $"Already holds a repository: {existing}. A second copy belongs on another disk.",
                "Removable disk",
                "Too small: only 8.0 GB free. The first backup may not fit.",
            ],
            notes);
    }

    [Fact]
    public async Task When_the_sources_size_is_known_a_drive_is_too_small_only_below_it()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var disk = Drive("E", "Backup disk", removable: true, free: 1536 * GB, total: 2048 * GB);
        var card = Drive("F", "SD card", removable: true, free: 8 * GB, total: 64 * GB);
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes = [disk, card];
        var form = await StartAddAsync(app);
        await app.UntilAsync(() => form.Drives.Count == 2, "the connected drives are listed");

        await app.OnUi(() => form.NeededBytes = 4 * GB);
        var small = await app.OnUi(() => form.Drives.Select(d => (d.IsTooSmall, d.Note)).ToList());
        await app.OnUi(() => form.NeededBytes = 10 * GB);
        var large = await app.OnUi(() => form.Drives.Select(d => (d.IsTooSmall, d.Note)).ToList());

        // 8 GB is below the floor for unknown sources, but holds 4 GB of them.
        Assert.Equal([(false, "Removable disk"), (false, "Removable disk")], small);
        Assert.Equal([(false, "Removable disk"), (true, "Too small: only 8.0 GB free for 10.0 GB of files. The first backup may not fit.")], large);
    }

    [Fact]
    public async Task Choosing_a_drive_puts_a_new_repository_in_its_ShadowBackup_folder_named_after_the_drive_and_the_summary_says_so()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var taken = Drive("D", "Data", removable: false, free: 700 * GB, total: 1024 * GB);
        await service.RegisterRepositoryAsync(Path.Combine(taken.Root, "ShadowBackup"), "desk", Password);
        var disk = Drive("E", "Backup disk", removable: true, free: 1536 * GB, total: 2048 * GB);
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes = [taken, disk];
        await app.UntilAsync(() => app.Session.Live.Repositories.Count == 1, "the app knows the registered repository");
        var form = await StartAddAsync(app);
        await app.UntilAsync(() => form.Drives.Count == 2, "the connected drives are listed");
        var before = await app.OnUi(() => (form.SummaryLocation, form.SummaryKind, form.SummaryContents));

        await app.OnUi(() => form.SelectedDrive = form.Drives.Single(d => d.Root == taken.Root));
        var refused = await app.OnUi(() => (form.SelectedDrive, form.Path));
        await app.OnUi(() => form.SelectedDrive = form.Drives.Single(d => d.Root == disk.Root));
        var chosen = await app.OnUi(() => (form.Path, form.Name, form.SummaryLocation, form.SummaryKind, form.SummaryContents));
        await app.OnUi(() =>
        {
            form.Password = Password;
            form.ConfirmPassword = Password;
        });
        var saved = await app.OnUi(() => app.Repositories.SaveAddAsync());

        var path = Path.Combine(disk.Root, "ShadowBackup");
        Assert.Equal(("Not chosen yet", string.Empty, "New, empty repository"), before);
        Assert.Equal((null, string.Empty), refused);
        Assert.Equal((path, "Backup disk", path, "Removable disk", "New, empty repository"), chosen);
        Assert.True(saved);
        await app.UntilAsync(() => app.Repositories.Repositories.Any(r => r.Name == "Backup disk" && r.Destination == path), "the new repository is listed");
    }

    [Fact]
    public async Task On_a_network_share_the_summary_says_network_share_and_no_drive_is_chosen()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var disk = Drive("E", "Backup disk", removable: true, free: 1536 * GB, total: 2048 * GB);
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes = [disk];
        var form = await StartAddAsync(app);
        await app.UntilAsync(() => form.Drives.Count == 1, "the connected drive is listed");
        await app.OnUi(() => form.SelectedDrive = form.Drives[0]);

        await app.OnUi(() => form.UseShare = true);
        var switched = await app.OnUi(() => (form.SelectedDrive, form.Path));
        await app.OnUi(() => form.Path = @"\\nas\backups");
        var summary = await app.OnUi(() => (form.IsShare, form.SummaryLocation, form.SummaryKind));

        Assert.Equal((null, string.Empty), switched);
        Assert.Equal((true, @"\\nas\backups", "Network share"), summary);
    }

    [Fact]
    public async Task When_the_drive_already_holds_a_repository_the_user_connects_to_it_with_its_password()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var disk = Drive("E", "Backup disk", removable: true, free: 1536 * GB, total: 2048 * GB);
        var existing = Path.Combine(disk.Root, "ShadowBackup");
        await InitOfflineAsync(existing);
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes = [disk];
        var form = await StartAddAsync(app);
        await app.UntilAsync(() => form.Drives.Count == 1, "the connected drive is listed");
        await app.OnUi(() => form.SelectedDrive = form.Drives[0]);
        await app.UntilAsync(() => form.HasFoundRepository, "the destination check finds the repository");
        var found = await app.OnUi(() => (form.HasFoundRepository, form.FoundRepositoryText, form.ConnectToFound, form.CreateBesideFound));
        await app.OnUi(() =>
        {
            form.ConnectToFound = true;
            form.Password = Password;
        });
        var connecting = await app.OnUi(() => (form.AttachExisting, form.Path, form.SummaryContents));
        var connected = await app.OnUi(() => app.Repositories.SaveAddAsync());

        Assert.Equal((true, $"{existing} holds a repository: created {MonthYearNow()}, no snapshots yet.", false, false), found);
        Assert.Equal((true, existing, "Existing repository"), connecting);
        Assert.True(connected);
        Assert.Null(await app.OnUi(() => app.Repositories.RecoveryKey));
        await app.UntilAsync(() => app.Repositories.Repositories.Any(r => r.Destination == existing), "the connected repository is listed");
    }

    [Fact]
    public async Task When_the_drive_already_holds_a_repository_the_user_creates_a_new_one_beside_it_and_the_old_one_is_untouched()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var disk = Drive("E", "Backup disk", removable: true, free: 1536 * GB, total: 2048 * GB);
        var existing = Path.Combine(disk.Root, "ShadowBackup");
        await InitOfflineAsync(existing);
        var oldFiles = Directory.GetFiles(existing, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
        await using var app = await TestApp.StartAsync(service);
        app.Volumes.Volumes = [disk];
        var form = await StartAddAsync(app);
        await app.UntilAsync(() => form.Drives.Count == 1, "the connected drive is listed");
        await app.OnUi(() => form.SelectedDrive = form.Drives[0]);
        await NewPasswordAndSaveAsync(app, form);

        await app.OnUi(() => form.CreateBesideFound = true);
        var beside = await app.OnUi(() => (form.CreateNew, form.Path, form.CreateBesideText, form.SummaryContents, form.HasFoundRepository));
        var created = await app.OnUi(() => app.Repositories.SaveAddAsync());
        await app.OnUi(() => app.Repositories.CloseRecoveryKey());

        var besidePath = existing + "-2";
        Assert.Equal((true, besidePath, $"An empty repository in {besidePath}. The old one isn't touched.", "New, empty repository", true), beside);
        Assert.True(created);
        await app.UntilAsync(() => app.Repositories.Repositories.Any(r => r.Destination == besidePath), "the new repository is listed");
        Assert.Equal(oldFiles, Directory.GetFiles(existing, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task Test_connection_says_connected_for_a_reachable_destination_and_the_plain_reason_when_it_is_not()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);
        var form = await StartAddAsync(app);
        var reachable = _temp.Combine("repo");
        var missing = _temp.Combine("missing", "repo");

        await app.OnUi(() => form.Path = reachable);
        await app.OnUi(() => form.TestConnectionCommand.ExecuteAsync(null));
        var connected = await app.OnUi(() => (form.ConnectionResult, form.IsConnected));
        await app.OnUi(() => form.Path = missing);
        var cleared = await app.OnUi(() => form.ConnectionResult);
        await app.OnUi(() => form.TestConnectionCommand.ExecuteAsync(null));
        var notFound = await app.OnUi(() => (form.ConnectionResult, form.IsConnected));

        Assert.Equal(("Connected", true), connected);
        Assert.Empty(cleared);
        Assert.Equal(($"The destination {missing} does not exist.", false), notFound);
        Assert.False(Directory.Exists(reachable));
        Assert.Empty(await app.OnUi(() => app.Repositories.Repositories));
    }

    [Fact]
    public async Task Test_connection_on_a_share_that_refuses_the_credential_says_so()
    {
        var unc = LoopbackShare.UncPathOf(_temp.Combine("repo"));
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);
        var form = await StartAddAsync(app);

        await app.OnUi(() =>
        {
            form.UseShare = true;
            form.Path = unc;
            form.ShareUserName = $"no-such-user-{Guid.NewGuid():N}"[..20];
            form.SharePassword = "wrong";
        });
        await app.OnUi(() => form.TestConnectionCommand.ExecuteAsync(null));

        Assert.Equal(($"{unc}: the share did not accept the user name and password.", false), await app.OnUi(() => (form.ConnectionResult, form.IsConnected)));
    }

    [Fact]
    public async Task A_chosen_folder_holding_a_repository_shows_when_it_was_created_its_snapshots_and_its_last_write()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        var source = _temp.Combine("Documents");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        using (var repository = await TestRepository.InitAsync(new LocalFileSystemBackend(path), Password, TestContext.Current.CancellationToken))
        {
            await repository.BackupAsync(new BackupRequest([source]) { ForceReread = true }, TestContext.Current.CancellationToken);
            await repository.BackupAsync(new BackupRequest([source]) { ForceReread = true }, TestContext.Current.CancellationToken);
        }

        var written = Directory.EnumerateFiles(Path.Combine(path, "snapshots")).Max(File.GetLastWriteTimeUtc);
        await using var app = await TestApp.StartAsync(service);
        var form = await StartAddAsync(app);
        app.Pickers.NextFolders.Enqueue(path);

        await app.OnUi(() => form.BrowseCommand.ExecuteAsync(null));
        await app.UntilAsync(() => form.HasFoundRepository, "the destination check finds the repository");

        var lastWritten = TimeText.Local(new DateTimeOffset(written, TimeSpan.Zero), TimeZoneInfo.Local);
        Assert.Equal(
            $"{path} holds a repository: created {MonthYearNow()}, 2 snapshots, last written {lastWritten}.",
            await app.OnUi(() => form.FoundRepositoryText));
    }

    [Fact]
    public async Task A_chosen_folder_holding_other_files_is_called_out()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var path = _temp.Combine("photos");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "cat.jpg"), "meow");
        var empty = _temp.Combine("empty");
        await using var app = await TestApp.StartAsync(service);
        var form = await StartAddAsync(app);

        await app.OnUi(() => form.Path = path);
        await app.UntilAsync(() => form.OtherFilesText.Length > 0, "the destination check finds other files");
        var other = await app.OnUi(() => (form.OtherFilesText, form.HasFoundRepository));
        await app.OnUi(() => form.Path = empty);
        var cleared = await app.OnUi(() => form.OtherFilesText);

        Assert.Equal(($"{path} holds other files. A new repository needs an empty folder.", false), other);
        Assert.Empty(cleared);
    }

    [Fact]
    public async Task A_destination_with_little_free_space_is_too_small_by_the_space_it_really_has()
    {
        var space = new FixedDestinationSpace(free: 10 * GB, total: 100 * GB);
        await using var service = await ServiceTestHost.StartAsync(space.Replace);
        await using var app = await TestApp.StartAsync(service);
        var form = await StartAddAsync(app);

        await app.OnUi(() => form.Path = _temp.Combine("repo"));
        await app.UntilAsync(() => form.TooSmallText.Length > 0, "the destination check measures the space");
        var tooSmall = await app.OnUi(() => form.TooSmallText);
        space.Free = 100 * GB;
        await app.OnUi(() => form.Path = _temp.Combine("other"));
        await app.UntilAsync(() => form.TooSmallText.Length == 0, "a roomy destination is not too small");

        Assert.Equal("Too small: only 10.0 GB free. The first backup may not fit.", tooSmall);
    }

    [Fact]
    public async Task A_share_with_little_free_space_is_too_small_by_the_space_it_really_has()
    {
        var unc = LoopbackShare.UncPathOf(_temp.Combine("repo"));
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);
        var space = new FixedDestinationSpace(free: 5 * GB, total: 100 * GB);
        await using var service = await ServiceTestHost.StartAsync(space.Replace);
        await using var app = await TestApp.StartAsync(service);
        var form = await StartAddAsync(app);

        await app.OnUi(() =>
        {
            form.UseShare = true;
            form.Path = unc;
        });
        await app.UntilAsync(() => form.TooSmallText.Length > 0, "the destination check measures the share");

        Assert.Equal("Too small: only 5.0 GB free. The first backup may not fit.", await app.OnUi(() => form.TooSmallText));
    }

    private static string MonthYearNow() => DateTimeOffset.Now.ToString("Y", System.Globalization.CultureInfo.GetCultureInfo("en-US"));

    private static async Task<bool> NewPasswordAndSaveAsync(TestApp app, AddRepositoryViewModel form)
    {
        await app.OnUi(() =>
        {
            form.Password = Password;
            form.ConfirmPassword = Password;
        });
        return await app.OnUi(() => app.Repositories.SaveAddAsync());
    }

    private static async Task InitOfflineAsync(string path)
    {
        using var repository = await Repository.InitAsync(
            new LocalFileSystemBackend(path), Credential.FromPassword(Password), TestContext.Current.CancellationToken);
    }

    private static async Task<AddRepositoryViewModel> StartAddAsync(TestApp app)
    {
        await app.OnUi(() => app.Repositories.StartAdd());
        return await app.OnUi(() => app.Repositories.Add!);
    }

    /// <summary>A drive whose root is a temp folder, so a repository can be created "on" it.</summary>
    private Volume Drive(string name, string label, bool removable, long free, long total)
    {
        var root = _temp.Combine($"drive-{name}") + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        return new Volume(root, label, removable, IsSystem: false, free, total);
    }
}
