using System.Security.AccessControl;
using System.Security.Cryptography;

using Grpc.Core;

using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.App.Tests;

/// <summary>
/// Repositories, over the real service: the list (destination, usage, key, maintenance), add (create or attach, with a
/// password, a recovery key, or on a share with credentials), forget key and unlock, a new recovery key with the
/// show-once flow, verify on demand, and the administrator-only actions gated exactly as the service authorizes them.
/// </summary>
public sealed class RepositoriesTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task A_new_repository_is_created_from_the_form_and_its_recovery_key_is_shown_once_to_copy_save_and_print()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);
        var path = _temp.Combine("backups");
        app.Pickers.NextFolders.Enqueue(path);
        var saved = _temp.Combine("recovery key.txt");
        app.Pickers.NextSaveFile = saved;

        await app.OnUi(() => app.Repositories.StartAdd());
        var form = await app.OnUi(() => app.Repositories.Add!);
        await app.OnUi(() => form.BrowseAsync());
        await app.OnUi(() =>
        {
            form.CreateNew = true;
            form.Name = "laptop";
            form.Password = Password;
            form.ConfirmPassword = "typo";
        });
        var mismatch = await app.OnUi(() => app.Repositories.SaveAddAsync());
        var mismatchError = await app.OnUi(() => form.PasswordError);
        await app.OnUi(() => form.ConfirmPassword = Password);
        Assert.True(await app.OnUi(() => app.Repositories.SaveAddAsync()), await app.OnUi(() => form.ErrorMessage));

        var shown = await app.OnUi(() => app.Repositories.RecoveryKey!);
        var key = await app.OnUi(() => shown.Key);
        await app.OnUi(() => shown.Copy());
        await app.OnUi(() => shown.SaveAsync());
        await app.OnUi(() => shown.PrintAsync());
        await app.OnUi(() =>
        {
            shown.IsSavedAcknowledged = true;
            app.Repositories.CloseRecoveryKey();
        });
        await app.UntilAsync(() => app.Repositories.Repositories.Count == 1, "the list shows the new repository");

        Assert.False(mismatch);
        Assert.Equal("The passwords don't match.", mismatchError);
        Assert.Null(await app.OnUi(() => app.Repositories.Add));
        Assert.Equal(path, await app.OnUi(() => form.Path));
        using (await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromRecoveryKey(key), Ct))
        {
        }

        Assert.Equal(key, app.Clipboard.Text);
        var file = await File.ReadAllTextAsync(saved, Ct);
        Assert.Contains(key, file, StringComparison.Ordinal);
        Assert.Contains("laptop", file, StringComparison.Ordinal);
        Assert.Equal(["Shadow Backup recovery key - laptop.txt"], app.Pickers.SuggestedSaveFileNames);
        var printed = Assert.Single(app.Printer.Printed);
        Assert.Contains(key, printed.Text, StringComparison.Ordinal);
        Assert.Null(await app.OnUi(() => app.Repositories.RecoveryKey));
        var item = await app.OnUi(() => app.Repositories.Repositories[0]);
        Assert.Equal(("laptop", path, "Local disk", "Key stored"), await app.OnUi(() => (item.Name, item.Destination, item.Kind, item.KeyText)));
    }

    [Fact]
    public async Task The_list_shows_destination_usage_key_and_maintenance_schedule()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await BackUpAsync(service);
        await using var app = await TestApp.StartAsync(service);

        await app.OnUi(() => app.Repositories.RefreshAsync());
        await app.UntilAsync(
            () => app.Repositories.Repositories.Count == 1 && app.Repositories.Repositories[0].LogicalText == "Your files in it: 5 bytes",
            "the list shows the repository's usage");
        var item = await app.OnUi(() => app.Repositories.Repositories[0]);

        Assert.Matches(@"^The repository takes [\d.,]+ (bytes|KB); [\d.,]+ (GB|TB) free of [\d.,]+ (GB|TB)$", await app.OnUi(() => item.UsageText));
        Assert.Equal(
            "Prune every 7 days, verify every 7 days, read 5% of the data every 30 days, not on battery",
            await app.OnUi(() => item.MaintenanceText));
        Assert.Equal("Key stored", await app.OnUi(() => item.KeyText));
    }

    [Fact]
    public async Task An_existing_repository_is_attached_with_its_password_or_its_recovery_key_and_a_wrong_password_shows_on_its_field()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);
        var first = _temp.Combine("first");
        var second = _temp.Combine("second");
        await InitOfflineAsync(first);
        var recoveryKey = await InitOfflineAsync(second);

        var wrong = await AddAsync(app, form =>
        {
            form.CreateNew = false;
            form.Path = first;
            form.Password = "wrong";
        });
        var wrongError = await app.OnUi(() => app.Repositories.Add!.PasswordError);
        await app.OnUi(() => app.Repositories.Add!.Password = Password);
        var withPassword = await app.OnUi(() => app.Repositories.SaveAddAsync());
        var withKey = await AddAsync(app, form =>
        {
            form.CreateNew = false;
            form.Path = second;
            form.UseRecoveryKey = true;
            form.RecoveryKey = recoveryKey;
        });
        await app.UntilAsync(() => app.Repositories.Repositories.Count == 2, "both attached repositories are listed");

        Assert.False(wrong);
        Assert.StartsWith("Wrong password", wrongError, StringComparison.Ordinal);
        Assert.True(withPassword);
        Assert.True(withKey);
        Assert.Null(await app.OnUi(() => app.Repositories.RecoveryKey));
        Assert.Equal(["first", "second"], await app.OnUi(() => app.Repositories.Repositories.Select(r => r.Name).ToList()));
    }

    [Fact]
    public async Task A_repository_on_an_smb_share_is_added_with_the_shares_credentials()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        using var account = LocalTestAccount.Create();
        var folder = _temp.Combine("share");
        Directory.CreateDirectory(folder);
        var security = new DirectoryInfo(folder).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            account.Sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(folder).SetAccessControl(security);
        var share = $"sb-ui-{Guid.NewGuid():N}"[..20];
        Assert.SkipUnless(LoopbackShare.TryCreateShare(share, folder), "'net share' could not create a loopback share.");
        try
        {
            await using var service = await ServiceTestHost.StartAsync();
            await using var app = await TestApp.StartAsync(service);
            var path = $@"\\{LoopbackShare.Servers.AppRepositories}\{share}\repo";

            var added = await AddAsync(app, form =>
            {
                form.CreateNew = true;
                form.Path = path;
                form.Password = Password;
                form.ConfirmPassword = Password;
                form.ShareUserName = $@"{Environment.MachineName}\{account.Name}";
                form.SharePassword = account.Password;
            });
            var isShare = await app.OnUi(() => app.Repositories.Add?.IsShare ?? true);

            Assert.True(added, await app.OnUi(() => app.Repositories.Add?.ErrorMessage ?? string.Empty));
            Assert.True(isShare);
            await app.OnUi(() =>
            {
                app.Repositories.RecoveryKey!.IsSavedAcknowledged = true;
                app.Repositories.CloseRecoveryKey();
            });
            await app.UntilAsync(() => app.Repositories.Repositories.Count == 1, "the share's repository is listed");
            var item = await app.OnUi(() => app.Repositories.Repositories[0]);
            Assert.Equal(("Network share", true), await app.OnUi(() => (item.Kind, item.Info.HasShareCredential)));
            Assert.True(File.Exists(Path.Combine(folder, "repo", "config")));
        }
        finally
        {
            LoopbackShare.DeleteShare(share);
        }
    }

    [Fact]
    public async Task Forgetting_the_key_explains_what_stops_and_unlocking_with_the_password_stores_it_again()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");

        await app.OnUi(() => app.Repositories.RequestForgetKey(item));
        var explanation = await app.OnUi(() => app.Repositories.ForgetKeyConfirmation);
        await app.OnUi(() => app.Repositories.ForgetKeyAcknowledged = true);
        await app.OnUi(() => app.Repositories.ConfirmForgetKeyAsync());
        await app.UntilAsync(() => !item.Info.KeyStored, "the list shows the key forgotten");
        var forgotten = await app.OnUi(() => (item.KeyText, item.CanUnlock, item.CanVerify, item.CanNewRecoveryKey));
        var storedAfterForget = (await ListAsync(service)).Single().KeyStored;

        await app.OnUi(() => app.Repositories.StartUnlock(item));
        await app.OnUi(() => app.Repositories.UnlockPassword = "wrong");
        var wrong = await app.OnUi(() => app.Repositories.ConfirmUnlockAsync());
        var wrongError = await app.OnUi(() => app.Repositories.UnlockError);
        await app.OnUi(() => app.Repositories.UnlockPassword = Password);
        var unlocked = await app.OnUi(() => app.Repositories.ConfirmUnlockAsync());
        await app.UntilAsync(() => item.Info.KeyStored, "the list shows the key stored again");

        Assert.Equal(
            $"The backups in {_temp.Combine("repo")} stay where they are, but this PC can't open the repository until its password or recovery key is entered again.",
            explanation);
        Assert.Equal(("Key forgotten: scheduled backups stop until you unlock it", true, false, false), forgotten);
        Assert.False(storedAfterForget);
        Assert.False(wrong);
        Assert.StartsWith("Wrong password", wrongError, StringComparison.Ordinal);
        Assert.True(unlocked);
        Assert.Null(await app.OnUi(() => app.Repositories.PendingUnlock));
        Assert.True((await ListAsync(service)).Single().KeyStored);
        Assert.Equal(("Key stored", false), await app.OnUi(() => (item.KeyText, item.CanUnlock)));
    }

    [Fact]
    public async Task Forget_key_stays_disabled_until_the_user_acknowledges_knowing_the_password_or_recovery_key()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        var source = _temp.Combine("Documents");
        Directory.CreateDirectory(source);
        await CliAsync(service, "plan", "create", "Docs", source, "--repo", "laptop");
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");
        await app.UntilAsync(() => app.Session.Live.Plans.Count == 1, "the app knows the plan");

        // The dialog: the user presses "Forget key" without ticking the acknowledgment (the real dialog keeps it disabled).
        app.Confirmations.Acknowledges = false;
        await app.OnUi(() => app.Repositories.ForgetKeyCommand.ExecuteAsync(item));
        var dialog = Assert.Single(app.Confirmations.Requests);
        var storedAfterUnacknowledged = (await ListAsync(service)).Single().KeyStored;

        // The ViewModel's own gate.
        await app.OnUi(() => app.Repositories.RequestForgetKey(item));
        var before = await app.OnUi(() => app.Repositories.ConfirmForgetKeyCommand.CanExecute(null));
        await app.OnUi(() => app.Repositories.ConfirmForgetKeyAsync());
        var storedWhileUnacknowledged = (await ListAsync(service)).Single().KeyStored;
        await app.OnUi(() => app.Repositories.ForgetKeyAcknowledged = true);
        var after = await app.OnUi(() => app.Repositories.ConfirmForgetKeyCommand.CanExecute(null));
        await app.OnUi(() => app.Repositories.CancelForgetKey());

        // Ticked: the key is forgotten.
        app.Confirmations.Acknowledges = true;
        await app.OnUi(() => app.Repositories.ForgetKeyCommand.ExecuteAsync(item));
        await app.UntilAsync(() => !item.Info.KeyStored, "the list shows the key forgotten");

        Assert.Equal("The repository key will be deleted from this PC", dialog.Title);
        Assert.Equal(
            $"The backups in {path} stay where they are, but this PC can't open the repository. The plans Docs won't run until its password or recovery key is entered again.",
            dialog.Text);
        Assert.Equal("I know this repository's password or recovery key", dialog.Acknowledgment);
        Assert.Equal(("Forget key", "Cancel", ConfirmationChoice.Cancel), (dialog.Confirm, dialog.Cancel, dialog.Default));
        Assert.True(storedAfterUnacknowledged);
        Assert.False(before);
        Assert.True(storedWhileUnacknowledged);
        Assert.True(after);
        Assert.False((await ListAsync(service)).Single().KeyStored);
    }

    [Fact]
    public async Task Removing_a_repository_says_it_leaves_the_app_only_and_the_backups_stay()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");
        app.Confirmations.Choice = ConfirmationChoice.Cancel;

        await app.OnUi(() => app.Repositories.RemoveCommand.ExecuteAsync(item));
        var dialog = Assert.Single(app.Confirmations.Requests);

        Assert.Equal("laptop will be removed from the app", dialog.Title);
        Assert.Equal("The backups at its destination aren't deleted; the app only stops tracking this repository.", dialog.Text);
        Assert.Equal("The repository can be added again with its password or recovery key.", dialog.Note);
        Assert.Equal(("Remove repository", "Cancel", ConfirmationChoice.Cancel), (dialog.Confirm, dialog.Cancel, dialog.Default));
        Assert.Null(dialog.Acknowledgment);
        Assert.Single(await ListAsync(service));
        Assert.Null(await app.OnUi(() => app.Repositories.PendingRemove));
    }

    [Fact]
    public async Task A_running_verify_shows_on_the_card_and_stop_ends_it()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");
        var idle = await app.OnUi(() => (item.IsMaintenanceRunning, item.StatusText));

        // A prune's exclusive lock holds a verify (started outside the app, as the scheduler would) at its start.
        RunInfo? ended = null;
        Task watching;
        using (var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct))
        await using (await repository.LockAsync(exclusive: true, "prune", Ct))
        {
            var call = service.RunsClient().Verify(new StartVerifyRequest { Repository = "laptop", LockWaitSeconds = 300 }, cancellationToken: Ct);
            watching = Task.Run(
                async () =>
                {
                    using (call)
                    {
                        while (await call.ResponseStream.MoveNext(Ct))
                        {
                            if (call.ResponseStream.Current.EventCase == RunEvent.EventOneofCase.Ended)
                            {
                                ended = call.ResponseStream.Current.Ended;
                            }
                        }
                    }
                },
                Ct);
            await app.UntilAsync(() => item.IsMaintenanceRunning, "the card shows the verify");
            var running = await app.OnUi(() => (item.StatusText, item.ActivityText, item.StopNote, item.CanStop));

            await app.OnUi(() => app.Repositories.StopCommand.ExecuteAsync(item));
            await watching.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await app.UntilAsync(() => !item.IsMaintenanceRunning, "the card no longer shows the verify");

            Assert.Equal(("Verifying", "Verifying the repository", "Stopping leaves the repository unchanged; the next verification starts from the beginning.", true), running);
        }

        Assert.Equal((false, "Ready"), idle);
        Assert.Equal(RunStatus.Cancelled, ended?.Status);
        Assert.Equal("Ready", await app.OnUi(() => item.StatusText));
    }

    [Fact]
    public async Task A_running_prune_shows_its_current_step_on_the_card()
    {
        var hold = new HeldDeletes();
        await using var service = await ServiceTestHost.StartAsync(hold.Hook);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");

        var shown = await PruneShowingActivityAsync(service, app, item, hold, "Pruning: reindexing");

        string[] steps =
        [
            "Pruning: marking the data in use",
            "Pruning: planning",
            "Pruning: repacking",
            "Pruning: reindexing",
            "Pruning: deleting unused data",
        ];
        var stepsShown = shown.Where(steps.Contains).ToList();
        Assert.NotEmpty(stepsShown);
        Assert.Equal(stepsShown.OrderBy(text => Array.IndexOf(steps, text)), stepsShown);
        Assert.All(shown, text => Assert.True(text.Length == 0 || text == "Pruning the repository" || steps.Contains(text), text));
        Assert.Equal(string.Empty, await app.OnUi(() => item.ActivityText));
    }

    /// <summary>
    /// Backs up twice with a change in between, forgets the older snapshot, and prunes it away outside the app (as the
    /// scheduler would); returns each activity text the card showed meanwhile. The prune is held before its first delete
    /// until the card shows <paramref name="reindexing"/>, so the test does not race a prune that ends in an instant.
    /// </summary>
    internal static async Task<List<string>> PruneShowingActivityAsync(ServiceTestHost service, TestApp app, RepositoryItem item, HeldDeletes hold, string reindexing)
    {
        using var temp = new TempDirectory();
        var source = Directory.CreateDirectory(temp.Combine("Documents")).FullName;
        for (var i = 0; i < 2; i++)
        {
            File.WriteAllBytes(Path.Combine(source, $"data{i}.bin"), RandomNumberGenerator.GetBytes(200_000));
            await CliAsync(service, "backup", source, "--repo", "laptop");
        }

        await CliAsync(service, "forget", "--repo", "laptop", "--keep-last", "1");
        var shown = new List<string>();
        await app.OnUi(() => item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RepositoryItem.ActivityText))
            {
                shown.Add(item.ActivityText);
            }
        });

        hold.Hold();
        var prune = CliAsync(service, "prune", "--repo", "laptop", "--waste-threshold", "0%");
        try
        {
            // A prune that fails before it deletes ends the wait too, and its failure is thrown below.
            await Task.WhenAny(hold.Reached, prune).WaitAsync(TestContext.Current.CancellationToken);
            await app.UntilAsync(() => item.ActivityText == reindexing, $"the card shows {reindexing}");
        }
        finally
        {
            hold.Release();
        }

        await prune;
        await app.UntilAsync(() => item.RecentMaintenance.Any(r => r.Info.Kind == RunKind.Prune), "the card lists the prune");
        return await app.OnUi(() => shown.ToList());
    }

    [Fact]
    public async Task The_card_lists_the_repositorys_recent_verify_and_prune_runs()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await BackUpAsync(service);
        await CliAsync(service, "verify", "--repo", "laptop");
        await CliAsync(service, "prune", "--repo", "laptop");
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");

        await app.OnUi(() => app.Repositories.RefreshAsync());
        await app.UntilAsync(() => item.RecentMaintenance.Count == 2, "the card lists both maintenance runs");
        var rows = await app.OnUi(() => item.RecentMaintenance.Select(r => (r.Kind, r.Outcome)).ToList());

        Assert.Equal([("Prune", "Succeeded"), ("Verify", "Succeeded")], rows);
    }

    [Fact]
    public async Task Each_side_pane_says_whether_it_is_open_and_the_side_panel_closes_with_the_last_one()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");
        var changed = new HashSet<string>();
        await app.OnUi(() => app.Repositories.PropertyChanged += (_, e) => changed.Add(e.PropertyName!));
        (bool Add, bool Unlock, bool Any) Panes() =>
            (app.Repositories.IsAddOpen, app.Repositories.IsUnlockOpen, app.Repositories.IsSidePanelOpen);

        var initial = await app.OnUi(Panes);
        await app.OnUi(() => app.Repositories.StartAdd());
        await app.OnUi(() => app.Repositories.StartUnlock(item));
        var both = await app.OnUi(Panes);
        await app.OnUi(() => app.Repositories.CloseAdd());
        var unlockOnly = await app.OnUi(Panes);
        await app.OnUi(() => app.Repositories.CancelUnlock());
        var none = await app.OnUi(Panes);

        Assert.Equal((false, false, false), initial);
        Assert.Equal((true, true, true), both);
        Assert.Equal((false, true, true), unlockOnly);
        Assert.Equal((false, false, false), none);
        Assert.Equal((false, false, false, false), await app.OnUi(() =>
            (app.Repositories.IsRecoveryKeyOpen, app.Repositories.IsChangePasswordOpen, app.Repositories.IsMaintenanceOpen, app.Repositories.IsSidePanelOpen)));
        Assert.Superset(
            new HashSet<string>
            {
                nameof(RepositoriesViewModel.IsAddOpen), nameof(RepositoriesViewModel.IsUnlockOpen), nameof(RepositoriesViewModel.IsSidePanelOpen),
            },
            changed);
    }

    [Fact]
    public async Task A_new_recovery_key_replaces_the_old_one_and_is_shown_once()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var path = _temp.Combine("repo");
        var reply = await service.RepositoriesClient().AddAsync(
            new AddRepositoryRequest { Path = path, Name = "laptop", Password = Password, Init = true }, cancellationToken: Ct);
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");

        await app.OnUi(() => app.Repositories.NewRecoveryKeyAsync(item));
        var shown = await app.OnUi(() => app.Repositories.RecoveryKey!);
        var (name, key, explanation) = await app.OnUi(() => (shown.RepositoryName, shown.Key, shown.Explanation));
        await app.OnUi(() =>
        {
            shown.IsSavedAcknowledged = true;
            app.Repositories.CloseRecoveryKey();
        });

        Assert.Equal("laptop", name);
        Assert.NotEqual(reply.RecoveryKey, key);
        Assert.Equal(
            "This is the new recovery key of \"laptop\". It is shown only now: copy it, save it to a file or print it, and keep it somewhere safe. The old recovery key no longer works.",
            explanation);
        using (await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromRecoveryKey(key), Ct))
        {
        }

        await Assert.ThrowsAsync<RepositoryException>(() => Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromRecoveryKey(reply.RecoveryKey), Ct));
        Assert.Null(await app.OnUi(() => app.Repositories.RecoveryKey));
    }

    [Fact]
    public async Task Done_stays_disabled_until_the_user_ticks_that_the_recovery_key_is_saved()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");

        await app.OnUi(() => app.Repositories.NewRecoveryKeyAsync(item));
        var shown = await app.OnUi(() => app.Repositories.RecoveryKey!);
        var before = await app.OnUi(() => (shown.CanFinish, app.Repositories.CloseRecoveryKeyCommand.CanExecute(null)));
        await app.OnUi(() => app.Repositories.CloseRecoveryKey());
        var stillOpen = await app.OnUi(() => app.Repositories.IsRecoveryKeyOpen);
        await app.OnUi(() => shown.IsSavedAcknowledged = true);
        var after = await app.OnUi(() => (shown.CanFinish, app.Repositories.CloseRecoveryKeyCommand.CanExecute(null)));
        await app.OnUi(() => app.Repositories.CloseRecoveryKeyCommand.Execute(null));

        Assert.Equal((false, false), before);
        Assert.True(stillOpen);
        Assert.Equal((true, true), after);
        Assert.False(await app.OnUi(() => app.Repositories.IsRecoveryKeyOpen));
    }

    [Fact]
    public async Task The_recovery_key_shows_in_groups_and_Copy_turns_into_Copied()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");

        await app.OnUi(() => app.Repositories.NewRecoveryKeyAsync(item));
        var shown = await app.OnUi(() => app.Repositories.RecoveryKey!);
        var before = await app.OnUi(() => (shown.IsCopied, shown.CopyText));
        await app.OnUi(() => shown.Copy());
        var after = await app.OnUi(() => (shown.IsCopied, shown.CopyText));
        var (key, groups) = await app.OnUi(() => (shown.Key, shown.Groups));

        Assert.Equal((false, "Copy"), before);
        Assert.Equal((true, "Copied"), after);
        Assert.Equal(8, groups.Count);
        Assert.All(groups, group => Assert.Equal(7, group.Length));
        Assert.Equal(key, string.Join('-', groups));
        Assert.Equal(key, app.Clipboard.Text);
    }

    [Fact]
    public async Task Changing_the_password_hints_its_strength_and_says_whether_both_entries_match()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");
        (string Strength, string Match, bool Matches) Hints() =>
            (app.Repositories.NewPasswordStrengthText, app.Repositories.PasswordMatchText, app.Repositories.PasswordsMatch);

        await app.OnUi(() => app.Repositories.StartChangePassword(item));
        var (empty, description) = await app.OnUi(() => (Hints(), app.Repositories.ChangePasswordDescription));
        await app.OnUi(() => app.Repositories.NewPassword = "abc");
        var weak = await app.OnUi(Hints);
        await app.OnUi(() => app.Repositories.NewPassword = "kuzey-fener-1987-incir");
        await app.OnUi(() => app.Repositories.ConfirmNewPassword = "kuzey-fener");
        var mismatch = await app.OnUi(Hints);
        var submitted = await app.OnUi(() => app.Repositories.ConfirmChangePasswordAsync());
        var error = await app.OnUi(() => app.Repositories.PasswordError);
        await app.OnUi(() => app.Repositories.ConfirmNewPassword = "kuzey-fener-1987-incir");
        var match = await app.OnUi(Hints);

        Assert.Equal((string.Empty, string.Empty, false), empty);
        Assert.Equal(
            $"{path}. The new password applies on every PC that opens the repository. The recovery key doesn't change.", description);
        Assert.Equal(("Weak · 3 characters", string.Empty, false), weak);
        Assert.Equal(("Strong · 22 characters", "The passwords don't match.", false), mismatch);
        Assert.False(submitted);
        Assert.Equal("The passwords don't match.", error);
        Assert.Equal(("Strong · 22 characters", "The two passwords match.", true), match);
    }

    [Fact]
    public async Task Verify_on_demand_checks_the_structure_or_a_data_sample_and_shows_what_it_found()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        await BackUpAsync(service);
        await using var app = await TestApp.StartAsync(service);
        var item = await ItemAsync(app, "laptop");

        await app.OnUi(() => app.Repositories.VerifyAsync(item, dataSample: false));
        var structural = await app.OnUi(() => (item.VerifyResult, item.VerifyProblems.Count, item.IsVerifying));
        await app.OnUi(() => app.Repositories.VerifyAsync(item, dataSample: true));
        var sample = await app.OnUi(() => item.VerifyResult);
        foreach (var pack in Directory.GetFiles(Path.Combine(path, "data"), "*", SearchOption.AllDirectories))
        {
            File.Delete(pack);
        }

        await app.OnUi(() => app.Repositories.VerifyAsync(item, dataSample: false));
        var damaged = await app.OnUi(() => (item.VerifyResult, item.VerifyProblems.ToList()));

        Assert.Matches(@"^No problems found\. Checked \d+ packs?\.$", structural.VerifyResult);
        Assert.Equal(0, structural.Count);
        Assert.False(structural.IsVerifying);
        Assert.Matches(@"^No problems found\. Checked \d+ packs? and read the data of \d+\.$", sample);
        Assert.Matches(@"^Found \d+ problems?\.$", damaged.VerifyResult);
        Assert.NotEmpty(damaged.Item2);
    }

    [Fact]
    public async Task Administrator_only_actions_are_enabled_exactly_as_the_service_authorizes_them()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await service.RegisterRepositoryAsync(_temp.Combine("mine"), "mine", Password);
        await service.RegisterRepositoryAsync(_temp.Combine("theirs"), "theirs", Password);
        await using (var db = StateDatabase.Open(service.DataDirectory))
        {
            db.Repositories.Single(r => r.Name == "theirs").OwnerSid = OtherSid;
            await db.SaveChangesAsync(Ct);
        }

        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Session.Status is not null, "the app knows the caller's role");
        await app.OnUi(() => app.Repositories.RefreshAsync());
        var mine = await ItemAsync(app, "mine");
        var theirs = await ItemAsync(app, "theirs");
        var shown = await app.OnUi(() => (
            ChangePassword: app.Repositories.CanChangePassword,
            Remove: app.Repositories.CanRemove,
            Maintenance: app.Repositories.CanEditMaintenance,
            NeedsAdministrator: app.Repositories.NeedsAdministrator,
            ForgetMine: mine.CanForgetKey,
            ForgetTheirs: theirs.CanForgetKey,
            NewKeyTheirs: theirs.CanNewRecoveryKey));

        // What the service allows this caller, asked directly.
        var client = service.RepositoriesClient();
        var allowed = (
            ChangePassword: await AllowedAsync(async () => await client.ChangePasswordAsync(new ChangePasswordRequest { Repository = "theirs", NewPassword = Password }, cancellationToken: Ct)),
            Maintenance: await AllowedAsync(async () => await client.SetMaintenanceAsync(
                new SetMaintenanceRequest { Repository = "theirs", Schedule = new MaintenanceSchedule { PruneEveryDays = 7, DataVerifyPercent = 5 } }, cancellationToken: Ct)),
            NewKeyTheirs: await AllowedAsync(async () => await client.NewRecoveryKeyAsync(new NewRecoveryKeyRequest { Repository = "theirs" }, cancellationToken: Ct)),
            ForgetTheirs: await AllowedAsync(async () => await client.ForgetKeyAsync(new ForgetKeyRequest { Repository = "theirs" }, cancellationToken: Ct)),
            ForgetMine: await AllowedAsync(async () => await client.ForgetKeyAsync(new ForgetKeyRequest { Repository = "mine" }, cancellationToken: Ct)),
            Remove: await AllowedAsync(async () => await client.RemoveAsync(new RemoveRepositoryRequest { Repository = "theirs" }, cancellationToken: Ct)));

        Assert.Equal(allowed.ChangePassword, shown.ChangePassword);
        Assert.Equal(allowed.Maintenance, shown.Maintenance);
        Assert.Equal(allowed.Remove, shown.Remove);
        Assert.Equal(allowed.NewKeyTheirs, shown.NewKeyTheirs);
        Assert.Equal(allowed.ForgetTheirs, shown.ForgetTheirs);
        Assert.Equal(allowed.ForgetMine, shown.ForgetMine);
        Assert.Equal(!Elevation.IsElevated, shown.NeedsAdministrator);
        Assert.Equal(Elevation.IsElevated, shown.Remove);
        Assert.True(shown.ForgetMine);
    }

    [Fact]
    public async Task A_standard_user_is_told_why_administrator_actions_are_unavailable_and_can_restart_as_administrator()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Session.Status is not null, "the app knows the caller's role");

        var note = await app.OnUi(() => app.Repositories.AdministratorNote);
        await app.OnUi(() => app.Repositories.RestartAsAdministrator());

        Assert.Equal(
            "Changing a repository's password, removing a repository and editing maintenance schedules need an administrator. Restart the app as administrator to do them.",
            note);
        Assert.Equal(1, app.Elevation.Restarts);
    }

    [Fact]
    public async Task An_administrator_changes_the_password_edits_maintenance_and_removes_a_repository()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync();
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilAsync(() => app.Session.Status is not null, "the app knows the caller's role");
        var item = await ItemAsync(app, "laptop");

        await app.OnUi(() => app.Repositories.StartChangePassword(item));
        await app.OnUi(() =>
        {
            app.Repositories.NewPassword = "new password";
            app.Repositories.ConfirmNewPassword = "new password";
        });
        Assert.True(await app.OnUi(() => app.Repositories.ConfirmChangePasswordAsync()), await app.OnUi(() => app.Repositories.PasswordError));

        await app.OnUi(() => app.Repositories.EditMaintenanceAsync(item));
        var editor = await app.OnUi(() => app.Repositories.Maintenance!);
        await app.OnUi(() =>
        {
            editor.PruneEveryDays = 14;
            editor.VerifyEveryDays = 0;
            editor.DataVerifyEveryDays = 60;
            editor.DataVerifyPercent = 10;
            editor.NotOnBattery = true;
        });
        Assert.True(await app.OnUi(() => app.Repositories.SaveMaintenanceAsync()), await app.OnUi(() => editor.ErrorMessage));
        await app.UntilAsync(() => item.MaintenanceText.StartsWith("Prune every 14 days", StringComparison.Ordinal), "the list shows the new schedule");
        var schedule = await service.RepositoriesClient().GetMaintenanceAsync(new GetMaintenanceRequest { Repository = "laptop" }, cancellationToken: Ct);

        await app.OnUi(() => app.Repositories.RequestRemove(item));
        var removeConfirmation = await app.OnUi(() => app.Repositories.RemoveConfirmation);
        await app.OnUi(() => app.Repositories.ConfirmRemoveAsync());
        await app.UntilAsync(() => app.Repositories.Repositories.Count == 0, "the removed repository leaves the list");

        using (await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword("new password"), Ct))
        {
        }

        Assert.Equal((14u, 0u, 60u, 10u, true), (schedule.Schedule.PruneEveryDays, schedule.Schedule.VerifyEveryDays, schedule.Schedule.DataVerifyEveryDays, schedule.Schedule.DataVerifyPercent, schedule.Schedule.NotOnBattery));
        Assert.Equal("Prune every 14 days, read 10% of the data every 60 days, not on battery", await app.OnUi(() => item.MaintenanceText));
        Assert.Equal(
            "The backups at its destination aren't deleted; the app only stops tracking this repository.",
            removeConfirmation);
        Assert.Empty(await ListAsync(service));
        Assert.True(File.Exists(Path.Combine(path, "config")));
    }

    private static async Task<bool> AllowedAsync(Func<Task> call)
    {
        try
        {
            await call();
            return true;
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.PermissionDenied)
        {
            return false;
        }
    }

    private static async Task<bool> AddAsync(TestApp app, Action<AddRepositoryViewModel> fill)
    {
        await app.OnUi(() => app.Repositories.StartAdd());
        await app.OnUi(() => fill(app.Repositories.Add!));
        return await app.OnUi(() => app.Repositories.SaveAddAsync());
    }

    private static async Task CliAsync(ServiceTestHost service, params string[] args)
    {
        var result = await service.Cli().RunAsync(args);
        Assert.True(result.ExitCode == ExitCode.Success, result.Error);
    }

    private static async Task<RepositoryItem> ItemAsync(TestApp app, string name)
    {
        await app.UntilAsync(() => app.Repositories.Repositories.Any(r => r.Name == name), $"the list shows {name}");
        return await app.OnUi(() => app.Repositories.Repositories.Single(r => r.Name == name));
    }

    private static async Task<IReadOnlyList<RepositoryInfo>> ListAsync(ServiceTestHost service) =>
        (await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories;

    /// <summary>A repository created outside the service; returns its recovery key.</summary>
    private static async Task<string> InitOfflineAsync(string path)
    {
        using var repository = await Repository.InitAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        return repository.InitialRecoveryKey!.ToDisplayString();
    }

    private async Task BackUpAsync(ServiceTestHost service)
    {
        var source = _temp.Combine("Documents");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        var result = await service.Cli().RunAsync("backup", source, "--repo", "laptop");
        Assert.Equal(ExitCode.Success, result.ExitCode);
    }
}
