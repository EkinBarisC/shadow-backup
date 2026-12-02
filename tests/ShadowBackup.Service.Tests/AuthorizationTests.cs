using System.Security.Principal;
using System.Text.Json;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// ADR 0008 through the real pipe identity. Each test asserts the behaviour for the role the runner has (a standard
/// user, or an elevated administrator) and skips when the runner has the other role.
/// </summary>
public sealed class AuthorizationTests
{
    private const string Password = "correct horse battery staple";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_standard_user_may_not_remove_a_repository_and_the_refusal_is_logged()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        await AddAsync(service, destination.Combine("repo"), "home");

        var error = await Assert.ThrowsAsync<RpcException>(async () =>
            await service.RepositoriesClient().RemoveAsync(new RemoveRepositoryRequest { Repository = "home" }, cancellationToken: Ct));

        Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
        Assert.Contains("Removing a repository requires an administrator", error.Status.Detail, StringComparison.Ordinal);
        Assert.Single((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
        Assert.Contains(ReadLogEvents(service), e =>
            e.TryGetProperty("Method", out var method) && method.GetString() == "/shadowbackup.v1.Repositories/Remove"
            && e.TryGetProperty("CallerSid", out var sid) && sid.GetString() == CurrentSid());
    }

    [Fact]
    public async Task A_standard_user_may_not_change_a_repository_password()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        await AddAsync(service, path, "home");

        var error = await Assert.ThrowsAsync<RpcException>(async () => await service.RepositoriesClient().ChangePasswordAsync(
            new ChangePasswordRequest { Repository = "home", NewPassword = "new password" }, cancellationToken: Ct));

        Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
        Assert.Contains("requires an administrator", error.Status.Detail, StringComparison.Ordinal);
        using var stillOld = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
    }

    [Fact]
    public async Task An_administrator_removes_a_repository_and_its_data_is_kept()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        await AddAsync(service, path, "home");

        var removed = await service.RepositoriesClient().RemoveAsync(new RemoveRepositoryRequest { Repository = "home" }, cancellationToken: Ct);

        Assert.Equal("home", removed.Repository.Name);
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
        using var stillThere = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
    }

    [Fact]
    public async Task An_administrator_changes_a_repository_password_with_the_stored_key()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        await AddAsync(service, path, "home");

        await service.RepositoriesClient().ChangePasswordAsync(new ChangePasswordRequest { Repository = "home", NewPassword = "new password" }, cancellationToken: Ct);

        using var opened = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword("new password"), Ct);
    }

    [Fact]
    public async Task The_owner_of_a_repository_may_forget_its_key()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        await AddAsync(service, destination.Combine("repo"), "home");

        var reply = await service.RepositoriesClient().ForgetKeyAsync(new ForgetKeyRequest { Repository = "home" }, cancellationToken: Ct);

        Assert.Equal(CurrentSid(), reply.Repository.OwnerSid);
        Assert.False(reply.Repository.KeyStored);
    }

    [Fact]
    public async Task A_call_naming_an_unknown_repository_fails_as_not_found()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var error = await Assert.ThrowsAsync<RpcException>(async () =>
            await service.RepositoriesClient().ForgetKeyAsync(new ForgetKeyRequest { Repository = "nowhere" }, cancellationToken: Ct));

        Assert.Equal(StatusCode.NotFound, error.StatusCode);
    }

    private static Task<AddRepositoryReply> AddAsync(ServiceTestHost service, string path, string name) =>
        service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = path, Name = name, Password = Password, Init = true }, cancellationToken: Ct).ResponseAsync;

    private static List<JsonElement> ReadLogEvents(ServiceTestHost service)
    {
        var events = new List<JsonElement>();
        foreach (var file in Directory.GetFiles(Path.Combine(service.DataDirectory, "logs"), "service-*.log"))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            events.AddRange(reader.ReadToEnd()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonDocument.Parse(line).RootElement));
        }

        return events;
    }

    private static string CurrentSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!.Value;
    }
}
