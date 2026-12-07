using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>Registering repositories with the service through the real client: the service then opens them with no password.</summary>
public sealed class RepositoryRegistrationTests
{
    private const string Password = "correct horse battery staple";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Init_through_the_service_creates_a_repository_that_opens_with_its_password_and_lists_it_with_its_key_stored()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");

        var reply = await service.RepositoriesClient().AddAsync(
            new AddRepositoryRequest { Path = path, Name = "laptop", Password = Password, Init = true }, cancellationToken: Ct);

        Assert.NotEmpty(reply.RecoveryKey);
        Assert.False(reply.AlreadyRegistered);
        using (var opened = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct))
        {
            Assert.Equal(reply.Repository.Id, opened.Id.ToString("D"));
        }

        using (await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromRecoveryKey(reply.RecoveryKey), Ct))
        {
        }

        var listed = Assert.Single((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
        Assert.Equal("laptop", listed.Name);
        Assert.Equal(path, listed.Path);
        Assert.Equal(DestinationKind.Local, listed.DestinationKind);
        Assert.True(listed.KeyStored);
        Assert.False(listed.HasShareCredential);
        Assert.Equal(CurrentSid(), listed.OwnerSid);
    }

    [Fact]
    public async Task An_existing_repository_is_attached_with_its_password_under_its_folder_name()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("nas-copy");
        var id = await InitOfflineAsync(path);

        var reply = await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = path, Password = Password }, cancellationToken: Ct);

        Assert.Equal(id.ToString("D"), reply.Repository.Id);
        Assert.Equal("nas-copy", reply.Repository.Name);
        Assert.Empty(reply.RecoveryKey);
        Assert.True(reply.Repository.KeyStored);
    }

    [Fact]
    public async Task Creating_a_repository_where_one_already_is_is_refused_naming_the_init_field_so_a_client_can_offer_to_attach_it()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        await InitOfflineAsync(path);

        var refusal = await Assert.ThrowsAsync<RpcException>(() => service.RepositoriesClient().AddAsync(
            new AddRepositoryRequest { Path = path, Password = "another", Init = true }, cancellationToken: Ct).ResponseAsync);

        Assert.Equal(StatusCode.FailedPrecondition, refusal.StatusCode);
        Assert.Equal("The destination already holds a repository.", refusal.Status.Detail);
        var violation = Assert.Single(FieldViolationTrailer.Of(refusal));
        Assert.Equal((RepositoryFields.Init, "The destination already holds a repository."), (violation.Field, violation.Message));
    }

    [Fact]
    public async Task An_existing_repository_is_attached_with_its_recovery_key()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        string recoveryKey;
        using (var created = await Repository.InitAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct))
        {
            recoveryKey = created.InitialRecoveryKey!.ToDisplayString();
        }

        var reply = await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = path, RecoveryKey = recoveryKey }, cancellationToken: Ct);

        Assert.True(reply.Repository.KeyStored);
    }

    [Fact]
    public async Task A_wrong_password_is_refused_and_nothing_is_registered()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        await InitOfflineAsync(path);

        var error = await Assert.ThrowsAsync<RpcException>(async () =>
            await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = path, Password = "wrong" }, cancellationToken: Ct));

        Assert.Equal(StatusCode.Unauthenticated, error.StatusCode);
        Assert.Contains("Wrong password", error.Status.Detail, StringComparison.Ordinal);
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
    }

    [Fact]
    public async Task A_name_already_registered_for_another_repository_is_refused_before_anything_is_created()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        await service.RepositoriesClient().AddAsync(
            new AddRepositoryRequest { Path = destination.Combine("first"), Name = "Backups", Password = Password, Init = true }, cancellationToken: Ct);

        var error = await Assert.ThrowsAsync<RpcException>(async () => await service.RepositoriesClient().AddAsync(
            new AddRepositoryRequest { Path = destination.Combine("second"), Name = "backups", Password = Password, Init = true }, cancellationToken: Ct));

        Assert.Equal(StatusCode.AlreadyExists, error.StatusCode);
        Assert.False(Directory.Exists(destination.Combine("second")));
    }

    [Theory]
    [InlineData(@"relative\path")]
    [InlineData("")]
    public async Task A_destination_that_is_not_a_fully_qualified_path_is_refused(string path)
    {
        await using var service = await ServiceTestHost.StartAsync();

        var error = await Assert.ThrowsAsync<RpcException>(async () =>
            await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = path, Password = Password, Init = true }, cancellationToken: Ct));

        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task A_share_credential_for_a_local_destination_is_refused()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();

        var error = await Assert.ThrowsAsync<RpcException>(async () => await service.RepositoriesClient().AddAsync(
            new AddRepositoryRequest
            {
                Path = destination.Combine("repo"),
                Password = Password,
                Init = true,
                ShareCredential = new ShareCredential { UserName = "nas-user", Password = "secret" },
            },
            cancellationToken: Ct));

        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task A_reopened_service_opens_a_registered_repository_with_no_password()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = path, Name = "home", Password = Password, Init = true }, cancellationToken: Ct);

        await service.RestartAsync();
        var reply = await service.RepositoriesClient().NewRecoveryKeyAsync(new NewRecoveryKeyRequest { Repository = "home" }, cancellationToken: Ct);

        // The service opened the repository with its stored key alone: the key it wrote opens the repository.
        using var opened = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromRecoveryKey(reply.RecoveryKey), Ct);
    }

    [Fact]
    public async Task Forgetting_the_key_revokes_unattended_access_until_the_repository_is_added_again()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        var added = await service.RepositoriesClient().AddAsync(
            new AddRepositoryRequest { Path = path, Name = "home", Password = Password, Init = true }, cancellationToken: Ct);

        var forgotten = await service.RepositoriesClient().ForgetKeyAsync(new ForgetKeyRequest { Repository = added.Repository.Id }, cancellationToken: Ct);

        Assert.False(forgotten.Repository.KeyStored);
        var refused = await Assert.ThrowsAsync<RpcException>(async () =>
            await service.RepositoriesClient().NewRecoveryKeyAsync(new NewRecoveryKeyRequest { Repository = "home" }, cancellationToken: Ct));
        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Contains("no longer holds the key", refused.Status.Detail, StringComparison.Ordinal);

        var again = await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = path, Password = Password }, cancellationToken: Ct);

        Assert.True(again.AlreadyRegistered);
        Assert.Equal("home", again.Repository.Name);
        Assert.True(again.Repository.KeyStored);
        await service.RepositoriesClient().NewRecoveryKeyAsync(new NewRecoveryKeyRequest { Repository = "home" }, cancellationToken: Ct);
    }

    [Fact]
    public async Task The_master_key_is_stored_only_DPAPI_protected()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = path, Password = Password, Init = true }, cancellationToken: Ct);
        byte[] masterKey;
        using (var opened = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct))
        {
            masterKey = opened.ExportMasterKey();
        }

        await service.StopAsync();

        // The database, its journal and everything else the service keeps: neither the key nor the password appears.
        foreach (var file in Directory.EnumerateFiles(service.DataDirectory, "*", SearchOption.AllDirectories))
        {
            var bytes = await File.ReadAllBytesAsync(file, Ct);
            Assert.False(bytes.AsSpan().IndexOf(masterKey) >= 0, $"{file} holds the master key unprotected.");
            Assert.False(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Password)) >= 0, $"{file} holds the password.");
        }
    }

    [Fact]
    public async Task A_repository_on_an_SMB_share_is_registered_as_an_SMB_destination()
    {
        using var destination = new TempDirectory();
        var unc = LoopbackShare.UncPathOf(destination.Combine("repo"));
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);
        await using var service = await ServiceTestHost.StartAsync();

        var reply = await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = unc, Name = "nas", Password = Password, Init = true }, cancellationToken: Ct);

        Assert.Equal(DestinationKind.Smb, reply.Repository.DestinationKind);
        Assert.False(reply.Repository.HasShareCredential);
        Assert.True(File.Exists(destination.Combine("repo", "shadow-backup.repo")));
    }

    [Fact]
    public async Task A_share_that_refuses_the_given_credential_fails_with_a_clear_error_and_registers_nothing()
    {
        using var destination = new TempDirectory();
        var unc = LoopbackShare.UncPathOf(destination.Combine("repo"));
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);
        await using var service = await ServiceTestHost.StartAsync();

        var error = await Assert.ThrowsAsync<RpcException>(async () => await service.RepositoriesClient().AddAsync(
            new AddRepositoryRequest
            {
                Path = unc,
                Password = Password,
                Init = true,
                ShareCredential = new ShareCredential { UserName = $"no-such-user-{Guid.NewGuid():N}"[..20], Password = "wrong" },
            },
            cancellationToken: Ct));

        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
        Assert.Contains("share", error.Status.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
    }

    [Fact]
    public async Task Unlocking_a_repository_on_a_share_connects_with_its_stored_share_credential()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        using var account = LocalTestAccount.Create();
        using var destination = new TempDirectory();
        var folder = destination.Combine("share");
        Directory.CreateDirectory(folder);
        var security = new DirectoryInfo(folder).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            account.Sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(folder).SetAccessControl(security);
        var share = $"sb-svc-{Guid.NewGuid():N}"[..20];
        Assert.SkipUnless(LoopbackShare.TryCreateShare(share, folder), "'net share' could not create a loopback share.");
        try
        {
            await using var service = await ServiceTestHost.StartAsync();
            var path = $@"\\{LoopbackShare.Servers.ServiceRegistration}\{share}\repo";
            await service.RepositoriesClient().AddAsync(
                new AddRepositoryRequest
                {
                    Path = path,
                    Name = "nas",
                    Password = Password,
                    Init = true,
                    ShareCredential = new ShareCredential { UserName = $@"{Environment.MachineName}\{account.Name}", Password = account.Password },
                },
                cancellationToken: Ct);

            // The stored account can no longer sign in: an unlock that gives no share credential must still use it, and
            // so be refused, rather than connect as the service's own account.
            // Windows keeps a connection made before the account was disabled (the service holds the repository
            // open), and even after it is closed reuses the signed-in session: a restart closes the connections and
            // ending the account's sessions on the share's side makes the unlock sign in again.
            account.Disable();
            await service.RestartAsync();
            LoopbackShare.CloseSessionsOf(account.Name);
            var refused = await Assert.ThrowsAsync<RpcException>(async () => await service.RepositoriesClient().AddAsync(
                new AddRepositoryRequest { Path = path, Name = "nas", Password = Password }, cancellationToken: Ct));

            Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
            Assert.Contains("share", refused.Status.Detail, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            LoopbackShare.DeleteShare(share);
        }
    }

    private static async Task<Guid> InitOfflineAsync(string path)
    {
        using var repository = await Repository.InitAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        return repository.Id;
    }

    private static string CurrentSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!.Value;
    }
}
