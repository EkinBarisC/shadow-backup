using ShadowBackup.App.Tests.Harness;
using ShadowBackup.Contracts;
using ShadowBackup.Service.State;

using static ShadowBackup.App.Tests.Harness.RunHistory;

namespace ShadowBackup.App.Tests;

public sealed class ActivityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_history_lists_runs_newest_first_and_explains_skipped_interrupted_retention_and_maintenance_runs()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var documents = (Guid.NewGuid(), "Documents");
        var backup = Run(Monday, plan: documents, duration: TimeSpan.FromSeconds(95));
        backup.Files = 1234;
        backup.BytesRead = 5 * 1024 * 1024;
        backup.BytesAdded = 1024;
        await PlantAsync(service,
            backup,
            Run(Monday.AddMinutes(2), plan: documents, kind: RunKindValue.Forget, trigger: "retention"),
            Run(Monday.AddHours(1), kind: RunKindValue.Prune, trigger: "schedule"),
            Run(Monday.AddHours(2), plan: documents, status: RunStatusValue.Skipped, trigger: "schedule", error: "The PC is on battery power."),
            Run(Monday.AddHours(3), plan: documents, status: RunStatusValue.Interrupted, trigger: "catch-up", error: "The service stopped."));
        await using var app = await TestApp.StartAsync(service);

        await app.OnUi(() => app.Activity.RefreshAsync());
        var rows = await app.OnUi(() => app.Activity.Runs.ToList());

        Assert.Equal(["Backup", "Backup", "Prune", "Forget", "Backup"], rows.Select(r => r.Kind));
        Assert.Equal(["Interrupted", "Skipped", "Succeeded", "Succeeded", "Succeeded"], rows.Select(r => r.Outcome));
        Assert.Equal(["Catch-up", "Scheduled", "Scheduled", "Retention", "Manual"], rows.Select(r => r.Trigger));
        Assert.Equal(["Documents", "Documents", "No plan", "Documents", "Documents"], rows.Select(r => r.Plan));
        Assert.Equal(
            [
                "The service stopped in the middle of this run (a shutdown, a crash or a power loss). The next backup reuses the data it already stored.",
                "A condition held this scheduled run back: The PC is on battery power. The plan runs once the condition clears.",
                "Repository maintenance the service runs on its own schedule.",
                "Applied the plan's retention policy after its backup.",
                string.Empty,
            ],
            rows.Select(r => r.Explanation));
        Assert.Equal("1 min 35 s", rows[^1].Duration);
        Assert.Equal("1,234 files, 5.0 MB read, 1.0 KB added", rows[^1].Summary);
        Assert.All(rows, r => Assert.NotEmpty(r.StartedAt));
    }
}
