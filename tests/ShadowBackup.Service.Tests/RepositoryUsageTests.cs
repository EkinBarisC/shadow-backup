using System.Text.RegularExpressions;

using Grpc.Core;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Index;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// <c>Repositories.GetUsage</c>: the bytes a repository takes on its destination, the deduplicated logical size of the
/// snapshots the caller may see, and the destination's free and total space, measured again after each backup and
/// prune and served with the time it was measured; and the usage event on the feed.
/// </summary>
public sealed partial class RepositoryUsageTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    // a.txt "alpha" and its copy count once, b.txt "beta": 5 + 4 bytes.
    private const long DocumentsLogical = 9;

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RepositoryPath => _temp.Combine("repo");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task After_a_backup_usage_counts_the_repositorys_files_and_each_distinct_content_once()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        var before = DateTimeOffset.UtcNow;

        await BackUpAsync(service, CreateDocuments());
        var usage = await UsageWhenAsync(service, u => u.LogicalBytes == DocumentsLogical && u.StoredBytes == StoredOnDisk());

        Assert.Equal(DocumentsLogical, usage.LogicalBytes);
        Assert.Equal(StoredOnDisk(), usage.StoredBytes);
        var drive = new DriveInfo(Path.GetPathRoot(RepositoryPath)!);
        Assert.Equal(drive.TotalSize, usage.TotalBytes);
        Assert.InRange(usage.FreeBytes, 1, usage.TotalBytes);
        Assert.InRange(usage.MeasuredAt.ToDateTimeOffset(), before, DateTimeOffset.UtcNow);
        Assert.Empty(usage.Error);
    }

    [Fact]
    public async Task Forget_and_prune_bring_the_logical_size_and_the_stored_bytes_down()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        var documents = CreateDocuments();
        File.WriteAllBytes(Path.Combine(documents, "big.bin"), TestData.Random(200_000, seed: 7));
        await BackUpAsync(service, documents);
        File.Delete(Path.Combine(documents, "big.bin"));
        await BackUpAsync(service, documents);
        var both = await UsageWhenAsync(service, u => u.LogicalBytes == DocumentsLogical + 200_000 && u.StoredBytes == StoredOnDisk());

        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("forget", "--repo", "laptop", "--keep-last", "1")).ExitCode);
        await UsageWhenAsync(service, u => u.LogicalBytes == DocumentsLogical);
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("prune", "--repo", "laptop", "--waste-threshold", "0")).ExitCode);
        var pruned = await UsageWhenAsync(service, u => u.StoredBytes == StoredOnDisk() && u.StoredBytes < both.StoredBytes);

        Assert.Equal(DocumentsLogical, pruned.LogicalBytes);
        Assert.True(both.StoredBytes - pruned.StoredBytes > 150_000, $"Prune freed only {both.StoredBytes - pruned.StoredBytes} bytes.");
        Assert.True(pruned.MeasuredAt > both.MeasuredAt);
    }

    [Fact]
    public async Task The_logical_size_counts_only_the_snapshots_the_caller_may_see()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        await BackUpAsync(service, CreateDocuments());
        var theirs = _temp.Combine("Theirs");
        Directory.CreateDirectory(theirs);
        File.WriteAllBytes(Path.Combine(theirs, "their.bin"), TestData.Random(1_000, seed: 3));
        File.WriteAllText(Path.Combine(theirs, "a.txt"), "alpha");
        await PlantSnapshotAsync(theirs, OtherSid);
        await PlantSnapshotAsync(theirs, ownerSid: null);

        // The service takes in snapshots another machine or account wrote when it starts.
        await service.RestartAsync();
        var usage = await UsageWhenAsync(service, u => u.StoredBytes == StoredOnDisk());

        // An administrator sees every snapshot ("alpha" is still counted once); a standard user only their own.
        Assert.Equal(Elevation.IsElevated ? DocumentsLogical + 1_000 : DocumentsLogical, usage.LogicalBytes);
    }

    [Fact]
    public async Task Usage_of_a_repository_on_an_smb_share_is_measured_through_the_share()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var share = LoopbackShare.UncPathOf(RepositoryPath);
        Assert.SkipWhen(share is null, LoopbackShare.SkipReason);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = share!, Name = "laptop", Password = Password, Init = true }, cancellationToken: Ct);

        await BackUpAsync(service, CreateDocuments());
        var usage = await UsageWhenAsync(service, u => u.LogicalBytes == DocumentsLogical && u.StoredBytes == StoredOnDisk());

        Assert.Equal(new DriveInfo(Path.GetPathRoot(RepositoryPath)!).TotalSize, usage.TotalBytes);
        Assert.InRange(usage.FreeBytes, 1, usage.TotalBytes);
        Assert.Empty(usage.Error);
    }

    [Fact]
    public async Task The_feed_starts_with_each_repositorys_usage_and_tells_when_it_changes()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        await UsageWhenAsync(service, u => u.MeasuredAt is not null);
        using var feed = EventFeed.Watch(service.CreateChannel());
        var snapshot = (await feed.NextAsync()).InitialState;

        await BackUpAsync(service, CreateDocuments());
        var changed = await feed.UntilAsync(e => e.RepositoryUsageChanged is { LogicalBytes: DocumentsLogical });

        var initial = Assert.Single(snapshot.RepositoryUsage);
        Assert.Equal(snapshot.Repositories[0].Id, initial.RepositoryId);
        Assert.Equal(0, initial.LogicalBytes);
        Assert.Equal(snapshot.Repositories[0].Id, changed.RepositoryUsageChanged.RepositoryId);
        Assert.True(changed.RepositoryUsageChanged.StoredBytes > initial.StoredBytes);
    }

    [Fact]
    public async Task Free_and_total_space_come_from_the_destination_and_an_unknown_repository_is_not_found()
    {
        var space = new FixedDestinationSpace(free: 5_000_000, total: 100_000_000);
        await using var service = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            space.Replace(services);
        });
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);

        var usage = await UsageWhenAsync(service, u => u.MeasuredAt is not null);
        var missing = await Assert.ThrowsAsync<RpcException>(async () =>
            await service.RepositoriesClient().GetUsageAsync(new GetRepositoryUsageRequest { Repository = "nope" }, cancellationToken: Ct));

        Assert.Equal((5_000_000L, 100_000_000L), (usage.FreeBytes, usage.TotalBytes));
        Assert.Equal(RepositoryPath, space.LastPath);
        Assert.Equal(StatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task While_snapshots_are_not_indexed_usage_says_so_and_the_feed_tells_when_the_index_is_complete()
    {
        var gate = new ClosedIndexingGate();
        await using var service = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            services.RemoveAll<IndexingGate>();
            services.AddSingleton<IndexingGate>(gate);
        });
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        await UsageWhenAsync(service, u => !u.IndexBuilding);
        using var feed = EventFeed.Watch(service.CreateChannel());
        var repositoryId = (await feed.NextAsync()).InitialState.Repositories[0].Id;

        await BackUpAsync(service, CreateDocuments());
        var building = await feed.UntilAsync(e => e.SnapshotIndexChanged is { Building: true });
        var whileBuilding = await UsageWhenAsync(service, u => u.IndexBuilding);
        gate.Open();
        var complete = await feed.UntilAsync(e => e.SnapshotIndexChanged is { Building: false });
        var afterwards = await UsageWhenAsync(service, u => !u.IndexBuilding);

        Assert.Equal(repositoryId, building.SnapshotIndexChanged.RepositoryId);
        Assert.Equal(0, whileBuilding.LogicalBytes);
        Assert.Equal(repositoryId, complete.SnapshotIndexChanged.RepositoryId);
        Assert.Equal(DocumentsLogical, afterwards.LogicalBytes);
    }

    /// <summary>Asks for the usage until it satisfies <paramref name="condition"/> (it is measured in the background).</summary>
    internal static async Task<RepositoryUsage> UsageWhenAsync(ServiceTestHost service, Func<RepositoryUsage, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var usage = await service.RepositoriesClient().GetUsageAsync(new GetRepositoryUsageRequest { Repository = "laptop" }, cancellationToken: Ct);
            if (usage.MeasuredAt is not null && condition(usage))
            {
                return usage;
            }

            Assert.True(DateTime.UtcNow < deadline, $"The usage never got there; last: {usage}");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>What the repository's files take on disk, read directly: the source of truth for stored bytes.</summary>
    private long StoredOnDisk() =>
        new DirectoryInfo(RepositoryPath).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);

    private string CreateDocuments()
    {
        var source = _temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "copy.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta");
        return source;
    }

    private static async Task BackUpAsync(ServiceTestHost service, string source)
    {
        var result = await service.Cli().RunAsync("backup", source, "--repo", "laptop");
        Assert.Equal(ExitCode.Success, result.ExitCode);
        Assert.Matches(SnapshotSaved(), result.Output);
    }

    private async Task PlantSnapshotAsync(string source, string? ownerSid)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        repository.FileSystem = Windows.WindowsFileSystemMetadata.Instance;
        var result = await repository.BackupAsync(new BackupRequest([source]) { OwnerSid = ownerSid, ForceReread = true }, Ct);
        Assert.NotNull(result.SnapshotId);
    }

    [GeneratedRegex("Snapshot ([0-9a-f]{64}) saved")]
    private static partial Regex SnapshotSaved();
}
