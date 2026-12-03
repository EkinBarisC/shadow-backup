using System.Security.Principal;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// <c>Events.Watch</c>: the service-wide feed Home, Activity, the tray and toasts follow. Its first message is the current
/// state; then runs, plans and repositories as they change, filtered by owner (ADR 0008), and consistent again after a
/// reconnect.
/// </summary>
public sealed class EventFeedTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string CurrentSid => WindowsIdentity.GetCurrent().User!.Value;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_first_message_is_the_current_state_with_runs_in_progress_plans_and_repositories()
    {
        var gate = GatedFileSystem.ForFileNamed("held.txt");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        await CreatePlanAsync(service, "Docs", "--daily", "21:30");
        var held = await CreatePlanAsync(service, "Held");
        File.WriteAllText(Path.Combine(held, "held.txt"), "held");
        using var run = new Contracts.Plans.PlansClient(service.CreateChannel()).Run(new RunPlanRequest { Plan = "Held" }, cancellationToken: Ct);
        await gate.Reached;

        using var feed = EventFeed.Watch(service.CreateChannel());
        var first = await feed.NextAsync();

        Assert.Equal(ServiceEvent.EventOneofCase.Snapshot, first.EventCase);
        var active = Assert.Single(first.Snapshot.ActiveRuns);
        Assert.Equal("Held", active.Run.PlanName);
        Assert.Equal(RunStatus.Running, active.Run.Status);
        Assert.Equal(["Docs", "Held"], first.Snapshot.Plans.Select(p => p.Definition.Name).Order());
        var docs = first.Snapshot.Plans.Single(p => p.Definition.Name == "Docs");
        Assert.NotNull(docs.NextRunAt);
        Assert.Null(docs.LastRun);
        Assert.Null(docs.LastSucceededAt);
        Assert.Equal(PlanWaitingReason.None, docs.WaitingReason);
        Assert.Equal("laptop", Assert.Single(first.Snapshot.Repositories).Name);
        gate.Release();
    }

    /// <summary>Creates a plan backing up a new folder named after it into "laptop"; returns the folder.</summary>
    private async Task<string> CreatePlanAsync(ServiceTestHost service, string name, params string[] options)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), name);
        var created = await service.Cli().RunAsync(["plan", "create", name, source, "--repo", "laptop", .. options]);
        Assert.True(created.ExitCode == ExitCode.Success, created.Error);
        return source;
    }
}
