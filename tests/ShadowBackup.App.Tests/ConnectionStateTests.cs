using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests;

/// <summary>Each way the app can fail to reach the service shows a banner saying what is wrong and what to do.</summary>
public sealed class ConnectionStateTests
{
    [Fact]
    public async Task A_connected_app_shows_no_banner()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service);

        await app.UntilStateAsync(ServiceConnectionState.Connected);

        Assert.False(await app.OnUi(() => app.Shell.ShowsConnectionBanner));
    }

    [Fact]
    public async Task The_banner_says_when_the_service_is_not_installed_and_to_install_Shadow_Backup_again()
    {
        await using var app = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()) with
        {
            QueryInstalledService = () => InstalledServiceState.NotInstalled,
        });

        await app.UntilStateAsync(ServiceConnectionState.NotInstalled);

        await AssertBannerAsync(app, "The Shadow Backup service is not installed", "Install Shadow Backup again");
    }

    [Fact]
    public async Task The_banner_says_when_the_service_is_not_running_and_how_to_start_it()
    {
        await using var app = await TestApp.StartAsync(TestApp.OptionsFor(UnservedPipe()) with
        {
            QueryInstalledService = () => InstalledServiceState.Stopped,
        });

        await app.UntilStateAsync(ServiceConnectionState.NotRunning);

        await AssertBannerAsync(app, "The Shadow Backup service is not running", "services.msc");
    }

    [Fact]
    public async Task The_banner_says_when_the_user_is_not_in_Shadow_Backup_Users_and_whom_to_ask()
    {
        // A pipe whose ACL does not admit this account, as the service's pipe refuses a user outside the group.
        var pipeName = UnservedPipe();
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        await using var server = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        await using var app = await TestApp.StartAsync(TestApp.OptionsFor(pipeName));

        await app.UntilStateAsync(ServiceConnectionState.NotAMember);

        await AssertBannerAsync(app, "Your account can't use Shadow Backup yet", "\"Shadow Backup Users\" group. Ask an administrator");
    }

    [Fact]
    public async Task The_banner_says_when_the_app_and_the_service_speak_different_protocols()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using var app = await TestApp.StartAsync(service, options => options with { ProtocolVersion = ServiceProtocol.Version - 1 });

        await app.UntilStateAsync(ServiceConnectionState.ProtocolMismatch);

        await AssertBannerAsync(app, "The app and the service are different versions", "Install Shadow Backup again");
        Assert.Equal("Unknown", await app.OnUi(() => app.Settings.ServiceVersion));
    }

    [Fact]
    public async Task The_app_refuses_a_pipe_that_is_not_served_by_the_service_account()
    {
        // Anyone may serve the pipe name while the real service is stopped; the installed service runs as LocalSystem.
        // The impostor accepts every connection, as a server does: each attempt the app makes is refused, so the state
        // stays NotTheService (a one-shot server would leave its pipe busy, which reads as "does not answer").
        var pipeName = UnservedPipe();
        using var impostorStops = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var impostor = ServeEveryConnectionAsync(pipeName, impostorStops.Token);
        await using var app = await TestApp.StartAsync(TestApp.OptionsFor(pipeName) with { ServiceAccount = ServiceChannel.LocalSystem });

        await app.UntilStateAsync(ServiceConnectionState.NotTheService);

        await AssertBannerAsync(app, "Shadow Backup could not verify its service", "nothing was sent to it");
        await impostorStops.CancelAsync();
        await impostor;
    }

    /// <summary>Serves <paramref name="pipeName"/> from this (non-service) account, accepting every connection.</summary>
    private static async Task ServeEveryConnectionAsync(string pipeName, CancellationToken stop)
    {
        var connected = new List<NamedPipeServerStream>();
        try
        {
            while (true)
            {
                var server = new NamedPipeServerStream(
                    pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                connected.Add(server);
                await server.WaitForConnectionAsync(stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var server in connected)
            {
                await server.DisposeAsync();
            }
        }
    }

    [Fact]
    public void Every_connection_state_has_a_title_and_every_problem_says_what_to_do()
    {
        var strings = new ReswStrings();
        foreach (var state in Enum.GetValues<ServiceConnectionState>())
        {
            Assert.NotEmpty(ConnectionText.Title(strings, state));
            var guidance = ConnectionText.Guidance(strings, state);
            Assert.Equal(state is ServiceConnectionState.Connected or ServiceConnectionState.Connecting, guidance.Length == 0);
        }
    }

    private static async Task AssertBannerAsync(TestApp app, string title, string guidance)
    {
        Assert.True(await app.OnUi(() => app.Shell.ShowsConnectionBanner));
        Assert.True(await app.OnUi(() => app.Shell.IsConnectionProblem));
        Assert.Equal(title, await app.OnUi(() => app.Shell.ConnectionTitle));
        Assert.Contains(guidance, await app.OnUi(() => app.Shell.ConnectionGuidance), StringComparison.Ordinal);

        // Settings reports the same state.
        Assert.Equal(title, await app.OnUi(() => app.Settings.ServiceStatus));
    }

    private static string UnservedPipe() => $"ShadowBackup.Tests.{Guid.NewGuid():N}";
}
