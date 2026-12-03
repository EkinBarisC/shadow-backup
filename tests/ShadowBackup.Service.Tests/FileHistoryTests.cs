using System.Security.Principal;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Index;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// <c>Snapshots.FileHistory</c>: every distinct version (by content) of one file across the snapshots the caller may
/// see, oldest first, each with the snapshots that hold it; the same whether served from the index cache or read from
/// the repository while it is still building.
/// </summary>
public sealed class FileHistoryTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RepositoryPath => _temp.Combine("repo");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Each_content_is_one_version_and_a_return_to_earlier_content_joins_the_earlier_version()
    {
        await using var service = await StartAsync();
        var source = CreateSource("Documents");
        var file = Path.Combine(source, "report.txt");
        File.WriteAllText(file, "first draft");
        var first = await PlantSnapshotAsync(source, Sid());
        File.WriteAllText(file, "second draft, longer");
        var second = await PlantSnapshotAsync(source, Sid());
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        var third = await PlantSnapshotAsync(source, Sid());
        File.WriteAllText(file, "first draft");
        var fourth = await PlantSnapshotAsync(source, Sid());

        var history = await IndexedHistoryAsync(service, @"Documents\report.txt");

        Assert.Equal(
            [
                (11L, new[] { first, fourth }),
                (20L, new[] { second, third }),
            ],
            history.Versions.Select(v => (v.Size, v.Snapshots.Select(s => s.Id).ToArray())));
        Assert.NotEqual(history.Versions[0].Fingerprint, history.Versions[1].Fingerprint);
        Assert.All(history.Versions.SelectMany(v => v.Snapshots), s => Assert.Equal(@"Documents\report.txt", s.Path));
    }

    private async Task<ServiceTestHost> StartAsync(IndexingGate? gate = null)
    {
        var service = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            if (gate is not null)
            {
                services.RemoveAll<IndexingGate>();
                services.AddSingleton(gate);
            }
        });
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        return service;
    }

    private static async Task<FileHistoryReply> HistoryAsync(ServiceTestHost service, string path) =>
        await service.SnapshotsClient().FileHistoryAsync(new FileHistoryRequest { Repository = "laptop", Path = path }, cancellationToken: Ct);

    /// <summary>The history once every visible snapshot is indexed: read again until the reply no longer says the index is building.</summary>
    private static async Task<FileHistoryReply> IndexedHistoryAsync(ServiceTestHost service, string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var reply = await HistoryAsync(service, path);
            if (!reply.IndexBuilding)
            {
                return reply;
            }

            Assert.True(DateTime.UtcNow < deadline, "The snapshots were not indexed in time.");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>A snapshot of <paramref name="source"/> owned by <paramref name="ownerSid"/> (or unowned), written directly into the repository.</summary>
    private async Task<string> PlantSnapshotAsync(string source, string? ownerSid)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        repository.FileSystem = Windows.WindowsFileSystemMetadata.Instance;
        var result = await repository.BackupAsync(new BackupRequest([source]) { OwnerSid = ownerSid, ForceReread = true }, Ct);
        return result.SnapshotId ?? throw new InvalidOperationException($"The planted backup ended {result.Outcome}: {result.Error}");
    }

    private static string Sid() => WindowsIdentity.GetCurrent().User!.Value;

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(source);
        return source;
    }
}
