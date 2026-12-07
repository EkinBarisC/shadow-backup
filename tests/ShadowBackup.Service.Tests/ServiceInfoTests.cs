using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

public sealed class ServiceInfoTests
{
    [Fact]
    public async Task The_handshake_returns_the_service_version_and_protocol_through_the_pipe()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var reply = await service.ServiceInfoClient().GetInfoAsync(
            new GetInfoRequest { ProtocolVersion = ServiceProtocol.Version, ClientVersion = "test" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ProductVersion.Core, reply.Version);
        Assert.Equal(ServiceProtocol.Version, reply.ProtocolVersion);
        Assert.Empty(reply.Running);
    }

    [Fact]
    public async Task The_handshake_says_whether_the_service_treats_the_caller_as_an_administrator()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var reply = await service.ServiceInfoClient().GetInfoAsync(
            ServiceConnection.Handshake("test"), cancellationToken: TestContext.Current.CancellationToken);

        // An elevated caller is an administrator to the service; a standard user (or a non-elevated administrator) is not.
        Assert.Equal(Elevation.IsElevated, reply.CallerIsAdministrator);
    }
}
