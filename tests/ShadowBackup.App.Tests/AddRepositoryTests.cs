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
        var notFound = await app.OnUi(() => form.HasFoundRepository);

        var created = await NewPasswordAndSaveAsync(app, form);
        var found = await app.OnUi(() => (form.HasFoundRepository, form.FoundRepositoryText, form.ConnectToFound, form.CreateBesideFound));
        await app.OnUi(() =>
        {
            form.ConnectToFound = true;
            form.Password = Password;
        });
        var connecting = await app.OnUi(() => (form.AttachExisting, form.Path, form.SummaryContents));
        var connected = await app.OnUi(() => app.Repositories.SaveAddAsync());

        Assert.False(notFound);
        Assert.False(created);
        Assert.Equal((true, $"{existing} already holds a repository.", false, false), found);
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
