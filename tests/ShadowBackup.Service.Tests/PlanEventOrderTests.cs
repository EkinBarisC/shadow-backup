using System.Data.Common;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Feed;
using ShadowBackup.Service.Plans;
using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// A plan's events reach the feed in the order of the changes they tell: clients apply them in that order (the App's
/// list, Home, the tray), so an event that tells an older state after a newer one leaves them showing the older.
/// </summary>
public sealed class PlanEventOrderTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    /// <summary>
    /// The end of a plan's backup tells the plan with its new last run, read from the database. When the plan is deleted
    /// while that read is under way, the change must not reach the feed after the deletion, which would bring the plan back.
    /// </summary>
    [Fact]
    public async Task A_change_read_before_its_plan_was_deleted_does_not_follow_the_deletion()
    {
        var database = $"Data Source={_temp.Combine("state.db")};Pooling=False";
        var gate = new RunsQueryGate();
        await using var provider = new ServiceCollection()
            .AddDbContext<StateDbContext>(options => options.UseSqlite(database).AddInterceptors(gate))
            .AddScoped<PlanInfos>()
            .AddSingleton<PlanWaitingReasons>()
            .BuildServiceProvider();
        var plan = await SeedPlanAsync(database);
        using var events = new ServiceEvents(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ServiceEvents>.Instance);
        using var feed = events.Subscribe(ownerFilter: null);

        // The change has read the plan and waits on its last run when the plan is deleted.
        var changing = events.PlanChangedAsync(plan.Id, PlanChange.Changed);
        await gate.Reached.WaitAsync(Ct);
        await using (var db = new StateDbContext(new DbContextOptionsBuilder<StateDbContext>().UseSqlite(database).Options))
        {
            db.Plans.Remove(await db.Plans.SingleAsync(p => p.Id == plan.Id, Ct));
            await db.SaveChangesAsync(Ct);
        }

        var deleting = events.PlanDeletedAsync(new PlanInfo { Id = plan.Id.ToString("D"), OwnerSid = plan.OwnerSid, Definition = new PlanDefinition { Name = plan.Name } });
        gate.Release();
        await changing.WaitAsync(Ct);
        await deleting.WaitAsync(Ct);

        var told = new List<ServiceEvent.EventOneofCase>();
        while (feed.Events.TryRead(out var serviceEvent))
        {
            told.Add(serviceEvent.EventCase);
        }

        Assert.Equal(ServiceEvent.EventOneofCase.PlanDeleted, told[^1]);
    }

    private static async Task<PlanRecord> SeedPlanAsync(string database)
    {
        await using var db = new StateDbContext(new DbContextOptionsBuilder<StateDbContext>().UseSqlite(database).Options);
        await db.Database.MigrateAsync(Ct);
        var repository = new RepositoryRegistration { Id = Guid.NewGuid(), Name = "laptop", Path = @"C:\repo", OwnerSid = "S-1-5-18" };
        var plan = new PlanRecord { Id = Guid.NewGuid(), Name = "Docs", OwnerSid = "S-1-5-18", RepositoryId = repository.Id, Sources = [@"C:\Docs"] };
        db.Repositories.Add(repository);
        db.Plans.Add(plan);
        await db.SaveChangesAsync(Ct);
        return plan;
    }

    /// <summary>Holds the first query of run history (a plan's last run) until released.</summary>
    private sealed class RunsQueryGate : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _held;

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"Runs\"", StringComparison.Ordinal) && Interlocked.Exchange(ref _held, 1) == 0)
            {
                _reached.TrySetResult();
                await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
    }
}
