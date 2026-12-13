using Grpc.Core;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// A verify's live progress: packs and bytes done out of their totals and problems found so far, on its run's event
/// stream and in the event feed's active-run state.
/// </summary>
public sealed class VerifyProgressTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_verify_streams_progress_that_reaches_its_totals(bool readData)
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await RepositoryWithSnapshotAsync(service);

        var progress = await VerifyProgressAsync(service, readData);

        var last = progress[^1];
        Assert.True(last.PacksTotal > 1, $"packs total {last.PacksTotal}");
        Assert.Equal(last.PacksTotal, last.PacksDone);
        Assert.True(last.BytesTotal > 0, $"bytes total {last.BytesTotal}");
        Assert.Equal(last.BytesTotal, last.BytesDone);
        Assert.Equal(0, last.Problems);
        Assert.Equal(readData, last.ReadData);
        Assert.All(progress, p => Assert.InRange(p.BytesDone, 0, p.BytesTotal));
    }

    [Fact]
    public async Task Problems_so_far_counts_the_problems_of_a_damaged_repository()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var path = await RepositoryWithSnapshotAsync(service);
        DamageLargestPack(path);

        var progress = await VerifyProgressAsync(service, readData: true);

        var last = progress[^1];
        Assert.True(last.Problems > 0, $"problems {last.Problems}");
        Assert.Equal(last.BytesTotal, last.BytesDone);
    }

    [Fact]
    public async Task A_verify_in_progress_carries_its_progress_in_the_active_run_state()
    {
        var gate = new GatedStorage(packsThrough: 1);
        await using var service = await ServiceTestHost.StartAsync(gate.Hook);
        await RepositoryWithSnapshotAsync(service);

        using var call = service.RunsClient().Verify(new StartVerifyRequest { Repository = "laptop", ReadData = true }, cancellationToken: Ct);
        try
        {
            await gate.Reached.WaitAsync(Ct);
            using var feed = EventFeed.Watch(service.CreateChannel());
            var state = (await feed.NextAsync()).InitialState;

            var active = Assert.Single(state.ActiveRuns);
            Assert.Equal(RunKind.Verify, active.Run.Kind);
            Assert.Equal(RunProgressEvent.ProgressOneofCase.Verify, active.Progress?.ProgressCase);
            var progress = active.Progress!.Verify;
            Assert.Equal(1, progress.PacksDone);
            Assert.True(progress.PacksTotal > 1, $"packs total {progress.PacksTotal}");
            Assert.InRange(progress.BytesDone, 1, progress.BytesTotal - 1);
            Assert.Equal(0, progress.Problems);
        }
        finally
        {
            gate.Release();
        }

        await foreach (var _ in call.ResponseStream.ReadAllAsync(Ct))
        {
        }
    }

    /// <summary>A repository registered as "laptop" (small packs, so its data spans several) with one snapshot.</summary>
    private async Task<string> RepositoryWithSnapshotAsync(ServiceTestHost service)
    {
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password, smallPacks: true);
        var source = Directory.CreateDirectory(_temp.Combine("Documents")).FullName;
        var bytes = new byte[200_000];
        new Random(18).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(source, "big.bin"), bytes);
        var backup = await service.Cli().RunAsync("backup", source, "--repo", "laptop");
        Assert.Equal(ExitCode.Success, backup.ExitCode);
        return path;
    }

    /// <summary>Verifies "laptop" through the service; every verify progress event of the run.</summary>
    private static async Task<List<Contracts.VerifyProgress>> VerifyProgressAsync(ServiceTestHost service, bool readData)
    {
        using var call = service.RunsClient().Verify(new StartVerifyRequest { Repository = "laptop", ReadData = readData }, cancellationToken: Ct);
        var progress = new List<Contracts.VerifyProgress>();
        await foreach (var runEvent in call.ResponseStream.ReadAllAsync(Ct))
        {
            if (runEvent.EventCase == RunEvent.EventOneofCase.VerifyProgress)
            {
                progress.Add(runEvent.VerifyProgress);
            }
        }

        Assert.NotEmpty(progress);
        return progress;
    }

    private static void DamageLargestPack(string path)
    {
        var pack = Directory.GetFiles(Path.Combine(path, "data"), "*", SearchOption.AllDirectories).MaxBy(file => new FileInfo(file).Length)!;
        var bytes = File.ReadAllBytes(pack);
        bytes[bytes.Length / 2] ^= 0x01;
        File.WriteAllBytes(pack, bytes);
    }
}
