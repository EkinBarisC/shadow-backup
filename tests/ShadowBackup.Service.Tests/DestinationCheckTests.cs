using System.Security.Principal;

using Grpc.Core;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

/// <summary>The destination check: whether a destination can be reached, or the plain reason why not, with nothing registered or created.</summary>
public sealed class DestinationCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_local_folder_is_reachable_and_nothing_is_registered()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();

        var reply = await service.RepositoriesClient().CheckDestinationAsync(
            new CheckDestinationRequest { Path = destination.Path }, cancellationToken: Ct);

        Assert.True(reply.Reachable);
        Assert.Empty(reply.Code);
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
    }

    [Fact]
    public async Task A_missing_folder_whose_parent_exists_is_reachable_and_is_not_created()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");

        var reply = await service.RepositoriesClient().CheckDestinationAsync(new CheckDestinationRequest { Path = path }, cancellationToken: Ct);

        Assert.True(reply.Reachable);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public async Task A_folder_under_a_missing_parent_is_not_found_and_nothing_is_created()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var parent = destination.Combine("missing");
        var path = Path.Combine(parent, "repo");

        var reply = await service.RepositoriesClient().CheckDestinationAsync(new CheckDestinationRequest { Path = path }, cancellationToken: Ct);

        Assert.False(reply.Reachable);
        Assert.Equal(ServiceMessageCodes.DestinationMissing, reply.Code);
        Assert.Equal([path], reply.Args);
        Assert.Contains(path, reply.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(parent));
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
    }

    [Fact]
    public async Task A_folder_the_caller_may_not_list_is_access_denied()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("denied");
        Directory.CreateDirectory(path);
        using var deny = Acl.Deny(path, WindowsIdentity.GetCurrent().User!);

        var reply = await service.RepositoriesClient().CheckDestinationAsync(new CheckDestinationRequest { Path = path }, cancellationToken: Ct);

        Assert.False(reply.Reachable);
        Assert.Equal(ServiceMessageCodes.DestinationAccessDenied, reply.Code);
        Assert.Equal([path], reply.Args);
    }

    [Fact]
    public async Task A_share_that_refuses_the_given_credential_is_reported_as_wrong_credentials_and_nothing_is_registered()
    {
        using var destination = new TempDirectory();
        var unc = LoopbackShare.UncPathOf(destination.Combine("repo"));
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);
        await using var service = await ServiceTestHost.StartAsync();

        var reply = await service.RepositoriesClient().CheckDestinationAsync(
            new CheckDestinationRequest
            {
                Path = unc,
                ShareCredential = new ShareCredential { UserName = $"no-such-user-{Guid.NewGuid():N}"[..20], Password = "wrong" },
            },
            cancellationToken: Ct);

        Assert.False(reply.Reachable);
        Assert.Equal(ServiceMessageCodes.DestinationCredentialsRejected, reply.Code);
        Assert.Equal([unc], reply.Args);
        Assert.False(Directory.Exists(destination.Combine("repo")));
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
    }

    [Fact]
    public async Task A_share_the_server_does_not_have_is_unreachable()
    {
        using var destination = new TempDirectory();
        Assert.SkipWhen(LoopbackShare.UncPathOf(destination.Path) is null, LoopbackShare.SkipReason);
        await using var service = await ServiceTestHost.StartAsync();
        var path = $@"\\localhost\sb-none-{Guid.NewGuid():N}"[..30] + @"\repo";

        var reply = await service.RepositoriesClient().CheckDestinationAsync(new CheckDestinationRequest { Path = path }, cancellationToken: Ct);

        Assert.False(reply.Reachable);
        Assert.Equal(ServiceMessageCodes.DestinationUnreachable, reply.Code);
        Assert.Equal([path], reply.Args);
    }

    [Fact]
    public async Task A_share_credential_for_a_local_folder_is_refused_as_an_invalid_request()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();

        var error = await Assert.ThrowsAsync<RpcException>(async () => await service.RepositoriesClient().CheckDestinationAsync(
            new CheckDestinationRequest { Path = destination.Path, ShareCredential = new ShareCredential { UserName = "u", Password = "p" } },
            cancellationToken: Ct));

        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }
}
