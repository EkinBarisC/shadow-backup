using Grpc.Core;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Contracts;
using ShadowBackup.FileSystem;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// A plan with a drive-connect trigger runs when its destination's volume arrives (fake system events), recognized by
/// the volume GUID captured when the repository was registered, never by drive letter.
/// </summary>
public sealed class DriveConnectTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");

    // Monday 1 June 2026, 10:00 UTC.
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The volume the temp folders (and so the test repositories) live on.</summary>
    private Guid Destination => VolumeLocation.VolumeIdOf(Path.GetPathRoot(_temp.Path)!)!.Value;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Connecting_the_destination_volume_runs_the_plans_with_a_drive_connect_trigger()
    {
        await using var service = await StartAsync();
        await CreatePlanAsync(service, "Docs", "--on-drive-connect");
        await CreatePlanAsync(service, "Nightly", "--daily", "02:00");

        await service.ActAsync(() => service.Events.ConnectVolume(Destination));
        var runs = await service.WaitForEndedRunsAsync(1);
        await Task.Delay(200, Ct);

        var run = Assert.Single(await service.RunsAsync());
        Assert.Equal("Docs", run.PlanName);
        Assert.Equal("drive-connect", run.Trigger);
        Assert.Equal(RunStatus.Succeeded, runs[0].Status);
        Assert.Equal(June1, run.StartedAt.ToDateTimeOffset());
    }

    [Fact]
    public async Task Connecting_other_volumes_does_nothing()
    {
        await using var service = await StartAsync();
        await CreatePlanAsync(service, "Docs", "--on-drive-connect");

        await service.ActAsync(() => service.Events.ConnectVolume(Guid.NewGuid()));
        await service.ActAsync(() => service.Events.ConnectVolume(Guid.NewGuid()));
        await Task.Delay(200, Ct);

        Assert.Empty(await service.RunsAsync());
    }

    [Fact]
    public async Task The_destination_is_found_through_its_volume_when_it_comes_back_with_another_drive_letter()
    {
        await using var service = await StartAsync();
        await CreatePlanAsync(service, "Docs", "--on-drive-connect");

        // The disk was registered under another letter, and comes back as the temp folder's drive.
        var free = FreeDriveLetter();
        await using (var db = StateDatabase.Open(service.Host.DataDirectory))
        {
            var registration = db.Repositories.Single();
            registration.Path = free + registration.Path[1..];
            await db.SaveChangesAsync(Ct);
        }

        await service.ActAsync(() => service.Events.ConnectVolume(Destination));
        var run = Assert.Single(await service.WaitForEndedRunsAsync(1));

        Assert.True(run.Status == RunStatus.Succeeded, run.Error);
        Assert.Equal("drive-connect", run.Trigger);
        var snapshots = await service.Host.Cli().RunAsync("snapshots", "--repo", "laptop");
        Assert.Contains("Docs", snapshots.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connecting_during_a_run_coalesces_into_one_follow_up_run()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await StartAsync(ReadThrough(gate));
        var source = await CreatePlanAsync(service, "Docs", "--on-drive-connect");
        File.WriteAllText(Path.Combine(source, "held.txt"), "held");

        await service.ActAsync(() => service.Events.ConnectVolume(Destination));
        await gate.Reached;
        await service.ActAsync(() => service.Events.ConnectVolume(Destination));
        await service.ActAsync(() => service.Events.ConnectVolume(Destination));
        var whileRunning = await service.RunsAsync();
        gate.Release();
        var runs = await service.WaitForEndedRunsAsync(2);
        await Task.Delay(200, Ct);

        Assert.Single(whileRunning);
        Assert.Equal(2, (await service.RunsAsync()).Count);
        Assert.All(runs, run => Assert.Equal(RunStatus.Succeeded, run.Status));
        Assert.All(runs, run => Assert.Equal("drive-connect", run.Trigger));
    }

    [Fact]
    public async Task A_paused_plan_does_not_run_when_its_drive_is_connected()
    {
        await using var service = await StartAsync();
        await CreatePlanAsync(service, "Docs", "--on-drive-connect");
        await service.CliActAsync("plan", "pause", "Docs");

        await service.ActAsync(() => service.Events.ConnectVolume(Destination));
        await Task.Delay(200, Ct);

        Assert.Empty(await service.RunsAsync());
    }

    [Fact]
    public async Task A_repository_registered_before_volumes_were_recorded_gets_its_volume_when_a_plan_is_saved()
    {
        await using var service = await StartAsync();
        await service.Host.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await using (var db = StateDatabase.Open(service.Host.DataDirectory))
        {
            var registration = db.Repositories.Single();
            registration.VolumeId = null;
            registration.PathOnVolume = null;
            await db.SaveChangesAsync(Ct);
        }

        await CreatePlanAsync(service, "Docs", "--on-drive-connect");
        await service.ActAsync(() => service.Events.ConnectVolume(Destination));
        var run = Assert.Single(await service.WaitForEndedRunsAsync(1));

        Assert.Equal("drive-connect", run.Trigger);
    }

    [Fact]
    public async Task A_drive_connect_trigger_is_refused_for_a_repository_on_a_share()
    {
        var share = LoopbackShare.UncPathOf(_temp.Combine("share-repo"));
        Assert.SkipWhen(share is null, LoopbackShare.SkipReason);
        await using var service = await StartAsync();
        await service.Host.RegisterRepositoryAsync(share!, "nas", Password);
        var source = _temp.Combine("Docs");
        Directory.CreateDirectory(source);

        var refused = await Assert.ThrowsAsync<RpcException>(() => service.Host.PlansClient().CreateAsync(
            new CreatePlanRequest
            {
                Definition = new PlanDefinition
                {
                    Name = "Docs",
                    Sources = { source },
                    Repository = "nas",
                    Triggers = { new PlanTrigger { DriveConnect = new DriveConnectTrigger() } },
                },
            },
            cancellationToken: Ct).ResponseAsync);

        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
        Assert.Contains("drive-connect trigger", refused.Status.Detail, StringComparison.Ordinal);
    }

    private static Task<ScheduledService> StartAsync(Action<IServiceCollection>? configure = null) =>
        ScheduledService.StartAsync(June1, Berlin, configure);

    /// <summary>Creates a plan backing up a new folder named after it into "laptop" (registered on first use); returns the folder.</summary>
    private async Task<string> CreatePlanAsync(ScheduledService service, string name, params string[] options)
    {
        var repository = _temp.Combine("repo");
        if (!Directory.Exists(repository))
        {
            await service.Host.RegisterRepositoryAsync(repository, "laptop", Password);
        }

        var source = _temp.Combine(name);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), name);
        await service.CliActAsync(["plan", "create", name, source, "--repo", "laptop", .. options]);
        return source;
    }

    private static char FreeDriveLetter()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        return Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c).Last(c => !used.Contains(c));
    }

    private static Action<IServiceCollection> ReadThrough(IFileSystemMetadata fileSystem) => services =>
    {
        services.RemoveAll<IFileSystemMetadata>();
        services.AddSingleton(fileSystem);
    };
}
