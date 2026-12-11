using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

public sealed class ServiceStatusCommandTests
{
    [Fact]
    public async Task Service_status_reports_a_reachable_service_its_version_and_that_nothing_is_running()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var result = await service.Cli().RunAsync("service", "status");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains($"reachable on pipe {service.PipeName}", result.Output, StringComparison.Ordinal);
        Assert.Contains($"Version:   {ProductVersion.Core}", result.Output, StringComparison.Ordinal);
        Assert.Contains("Running:   nothing", result.Output, StringComparison.Ordinal);
        Assert.Empty(result.Error);
    }

    [Fact]
    public async Task Service_status_says_when_an_update_is_available()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await new Contracts.Updates.UpdatesClient(service.CreateChannel()).CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: TestContext.Current.CancellationToken);

        var result = await service.Cli().RunAsync("service", "status");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Contains($"Version:   {ProductVersion.Core} (update available: {ProductVersion.Next})", result.Output, StringComparison.Ordinal);
        Assert.Contains($"Updates:   checked daily; release notes of {ProductVersion.Next}: {FakeGitHubReleases.ReleasePageUrl($"v{ProductVersion.Next}")}", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_status_says_why_the_last_update_check_failed()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.FailWith(System.Net.HttpStatusCode.TooManyRequests);
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await new Contracts.Updates.UpdatesClient(service.CreateChannel()).CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: TestContext.Current.CancellationToken);

        var result = await service.Cli().RunAsync("service", "status");

        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.DoesNotContain("update available", result.Output, StringComparison.Ordinal);
        Assert.Contains("Updates:   checked daily; the last check failed: GitHub refused the update check for now (HTTP 429", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_administrator_turns_the_update_check_off_and_on_from_the_cli()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var feed = await FakeGitHubReleases.StartAsync();
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);

        var off = await service.Cli().RunAsync("service", "update-check", "off");
        var status = await service.Cli().RunAsync("service", "status");
        var on = await service.Cli().RunAsync("service", "update-check", "on");

        Assert.Equal(ExitCode.Success, off.ExitCode);
        Assert.Contains("The update check is off: the service makes no requests to GitHub.", off.Output, StringComparison.Ordinal);
        Assert.Contains("Updates:   off", status.Output, StringComparison.Ordinal);
        Assert.Equal(ExitCode.Success, on.ExitCode);
        Assert.Contains("The update check is on: the service checks GitHub for a newer release once a day.", on.Output, StringComparison.Ordinal);
        Assert.Empty(feed.Requests);
    }

    [Fact]
    public async Task A_standard_user_may_not_turn_the_update_check_off_from_the_cli()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();

        var result = await service.Cli().RunAsync("service", "update-check", "off");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("Turning the update check on or off requires an administrator", result.Error, StringComparison.Ordinal);
        Assert.Contains("Updates:   checked daily", (await service.Cli().RunAsync("service", "status")).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_update_check_accepts_only_on_or_off()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var result = await service.Cli().RunAsync("service", "update-check", "maybe");

        Assert.NotEqual(ExitCode.Success, result.ExitCode);
    }

    [Fact]
    public async Task Service_status_says_when_the_service_is_not_installed()
    {
        var result = await UnservedPipeCli().WithInstalledService(InstalledServiceState.NotInstalled).RunAsync("service", "status");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("The Shadow Backup service is not installed", result.Error, StringComparison.Ordinal);
        Assert.Contains("dev-setup.ps1", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_status_says_when_the_service_is_installed_but_not_running()
    {
        var result = await UnservedPipeCli().WithInstalledService(InstalledServiceState.Stopped).RunAsync("service", "status");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("The Shadow Backup service is not running", result.Error, StringComparison.Ordinal);
        Assert.Contains("sc.exe start ShadowBackup", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_status_says_when_a_running_service_does_not_answer_on_the_pipe()
    {
        var cli = UnservedPipeCli(out var pipeName).WithInstalledService(InstalledServiceState.Running);

        var result = await cli.RunAsync("service", "status");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains($"does not answer on pipe {pipeName}", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_status_says_when_the_user_is_not_in_Shadow_Backup_Users()
    {
        // A pipe whose ACL does not admit this account, as the service's pipe refuses a user outside the group.
        var pipeName = $"ShadowBackup.Tests.{Guid.NewGuid():N}";
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        await using var server = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);

        var result = await new CliRunner().Online().WithEnvironment(CliEnvironment.PipeVariable, pipeName).WithInstalledService(InstalledServiceState.Running)
            .RunAsync("service", "status");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("\"Shadow Backup Users\"", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_cli_refuses_a_fake_service_that_does_not_run_as_the_service_account()
    {
        // Anyone may serve the pipe name while the real service is stopped; the installed service runs as LocalSystem.
        var pipeName = $"ShadowBackup.Tests.{Guid.NewGuid():N}";
        await using var fake = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        _ = fake.WaitForConnectionAsync(TestContext.Current.CancellationToken);

        var result = await new CliRunner().Online().WithEnvironment(CliEnvironment.PipeVariable, pipeName)
            .WithServiceAccount(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null))
            .RunAsync("service", "status");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("is not the Shadow Backup service", result.Error, StringComparison.Ordinal);
        Assert.Contains("nothing was sent", result.Error, StringComparison.Ordinal);
    }

    private static CliRunner UnservedPipeCli() => UnservedPipeCli(out _);

    private static CliRunner UnservedPipeCli(out string pipeName)
    {
        pipeName = $"ShadowBackup.Tests.{Guid.NewGuid():N}";
        return new CliRunner().Online().WithEnvironment(CliEnvironment.PipeVariable, pipeName);
    }
}
