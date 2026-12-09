using ShadowBackup.Contracts;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>Waiting for the service's Index cache, so a test sees the app read from the index and nothing else.</summary>
internal static class ServiceIndex
{
    /// <summary>
    /// Waits until every snapshot of <paramref name="repository"/> is indexed and measured. A backup asks for its snapshot
    /// to be indexed before it ends, so after it the usage says "building" until the index has it. Until then the
    /// Restore screen's search, history and tree read from the repository, and once the feed says the index is complete
    /// they read again, replacing what a test may just have read.
    /// </summary>
    public static async Task UntilIndexedAsync(this ServiceTestHost service, string repository)
    {
        var deadline = DateTime.UtcNow + TestPatience.ServiceAction;
        while (await service.RepositoriesClient().GetUsageAsync(new GetRepositoryUsageRequest { Repository = repository }, cancellationToken: TestContext.Current.CancellationToken)
            is not { MeasuredAt: not null, IndexBuilding: false })
        {
            Assert.True(DateTime.UtcNow < deadline, $"The repository {repository} was not indexed in time.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }
}
