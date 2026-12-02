using Vss.Net;

namespace ShadowBackup.Service.Tests;

/// <summary>Startup recovery (story 4): shadow copy sets the service's requester left behind are deleted when it starts.</summary>
public sealed class ShadowCopyRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Orphaned_shadow_copy_sets_of_the_service_are_deleted_at_startup()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync(configureServices: null);
        await service.StopAsync();
        using var temp = new TempDirectory();

        // A set recorded under the service's requester name and held by another instance: what a crashed run leaves.
        var crashed = new VssRequester(new VssRequesterOptions { Name = Contracts.ServiceEndpoint.ServiceName, StateDirectory = service.VssStateDirectory });
        await using var leftBehind = await crashed.CreateSnapshotSetAsync([temp.Path], Ct);
        var observer = new VssRequester(new VssRequesterOptions { Name = Contracts.ServiceEndpoint.ServiceName, StateDirectory = service.VssStateDirectory });
        Assert.Contains(await observer.GetOrphanedSetsAsync(Ct), orphan => orphan.Id == leftBehind.Id);

        await service.RestartAsync();
        await WaitUntilAsync(async () => (await observer.GetOrphanedSetsAsync(Ct)).Count == 0);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        while (!await condition())
        {
            await Task.Delay(100, timeout.Token);
        }
    }
}
