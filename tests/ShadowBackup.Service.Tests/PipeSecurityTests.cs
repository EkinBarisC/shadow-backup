using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

using Grpc.Core;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

public sealed class PipeSecurityTests
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    [Fact]
    public async Task Only_the_service_account_may_create_instances_of_the_service_pipe()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var rules = await ReadPipeRulesAsync(service.PipeName);

        using var current = WindowsIdentity.GetCurrent();
        var creators = rules.Where(rule => rule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance)).Select(rule => rule.IdentityReference).ToList();
        Assert.Equal([current.User!], creators);
        Assert.All(rules, rule => Assert.Equal(AccessControlType.Allow, rule.AccessControlType));
        Assert.Contains(rules, rule => rule.IdentityReference == Administrators && rule.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite));
    }

    [Fact]
    public async Task Shadow_Backup_Users_may_connect_to_the_service_pipe_when_the_group_exists()
    {
        var group = ServicePipeSecurity.FindUsersGroup();
        Assert.SkipWhen(group is null, $"The local \"{ServiceEndpoint.UsersGroupName}\" group does not exist (scripts/dev-setup.ps1 creates it).");
        await using var service = await ServiceTestHost.StartAsync();

        var rules = await ReadPipeRulesAsync(service.PipeName);

        var members = Assert.Single(rules, rule => rule.IdentityReference == group);
        Assert.True(members.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite));
        Assert.False(members.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
    }

    [Fact]
    public async Task Nobody_else_is_granted_anything_on_the_service_pipe()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var rules = await ReadPipeRulesAsync(service.PipeName);

        using var current = WindowsIdentity.GetCurrent();
        var allowed = new HashSet<IdentityReference> { current.User!, Administrators };
        if (ServicePipeSecurity.FindUsersGroup() is { } group)
        {
            allowed.Add(group);
        }

        Assert.All(rules, rule => Assert.Contains(rule.IdentityReference, allowed));
    }

    [Fact]
    public async Task A_client_granted_the_member_rights_can_call_but_cannot_create_a_server_instance()
    {
        // The pipe ACL a member of "Shadow Backup Users" gets, with this test's account in the member role and
        // LocalSystem as the service account: connecting works, standing up a rogue server does not.
        using var current = WindowsIdentity.GetCurrent();
        var pipeName = $"ShadowBackup.Tests.{Guid.NewGuid():N}";
        var security = ServicePipeSecurity.Create(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), current.User);
        await using var server = NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);

        Assert.Throws<UnauthorizedAccessException>(() =>
            new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances).Dispose());

        var accepted = server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        await client.ConnectAsync(5000, TestContext.Current.CancellationToken);
        await accepted;
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task The_service_refuses_to_start_on_a_pipe_name_another_process_already_serves()
    {
        var squatted = $"ShadowBackup.Tests.{Guid.NewGuid():N}";
        await using var squatter = new NamedPipeServerStream(squatted, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var service = await ServiceTestHost.StartAsync($"{ServiceSettings.SectionName}:{nameof(ServiceSettings.PipeName)}={squatted}");
        });
    }

    [Fact]
    public async Task A_call_on_a_pipe_nobody_serves_fails_as_not_listening()
    {
        using var channel = ServiceChannel.Create($"ShadowBackup.Tests.{Guid.NewGuid():N}", TimeSpan.FromMilliseconds(200));

        var failure = await Assert.ThrowsAsync<RpcException>(async () =>
            await new ServiceInfo.ServiceInfoClient(channel).GetInfoAsync(new GetInfoRequest(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ServiceConnectionFailure.NotListening, ServiceChannel.ClassifyFailure(failure));
    }

    [Fact]
    public async Task A_call_the_pipe_acl_refuses_fails_as_access_denied()
    {
        // A pipe whose ACL does not admit this account, like the service's pipe for a user outside "Shadow Backup Users".
        var pipeName = $"ShadowBackup.Tests.{Guid.NewGuid():N}";
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        await using var server = NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        using var channel = ServiceChannel.Create(pipeName, TimeSpan.FromSeconds(2));

        var failure = await Assert.ThrowsAsync<RpcException>(async () =>
            await new ServiceInfo.ServiceInfoClient(channel).GetInfoAsync(new GetInfoRequest(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ServiceConnectionFailure.AccessDenied, ServiceChannel.ClassifyFailure(failure));
    }

    [Fact]
    public async Task A_client_sends_nothing_to_a_pipe_server_that_is_not_the_service_account()
    {
        // A fake service: a standard user's process serving the pipe while the real service is not running.
        var pipeName = $"ShadowBackup.Tests.{Guid.NewGuid():N}";
        await using var fake = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accepted = fake.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        using var channel = ServiceChannel.Create(pipeName, TimeSpan.FromSeconds(2));

        var failure = await Assert.ThrowsAsync<RpcException>(async () =>
            await new ServiceInfo.ServiceInfoClient(channel).GetInfoAsync(new GetInfoRequest(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ServiceConnectionFailure.NotTheService, ServiceChannel.ClassifyFailure(failure));
        await accepted;
        var received = new byte[64];
        Assert.Equal(0, await fake.ReadAsync(received, TestContext.Current.CancellationToken));
    }

    private static async Task<List<PipeAccessRule>> ReadPipeRulesAsync(string pipeName)
    {
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        await client.ConnectAsync(5000, TestContext.Current.CancellationToken);
        return client.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
    }
}
