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

        Assert.Equal("0.1.0", reply.Version);
        Assert.Equal(ServiceProtocol.Version, reply.ProtocolVersion);
        Assert.Empty(reply.Running);
    }
}
