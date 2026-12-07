using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Tests;

/// <summary>ADR 0012: the state schema evolves only through migrations, and they always describe the current model.</summary>
public sealed class StateMigrationTests
{
    [Fact]
    public async Task All_migrations_apply_to_an_empty_database_and_match_the_model()
    {
        using var folder = new TempDirectory();
        var options = new DbContextOptionsBuilder<StateDbContext>()
            .UseSqlite($"Data Source={folder.Combine("state.db")};Pooling=False")
            .Options;
        await using var context = new StateDbContext(options);

        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        Assert.False(context.Database.HasPendingModelChanges(), "The model has changes no migration describes; add a migration.");
        Assert.Empty(await context.Repositories.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Plans_saved_before_wait_for_idle_existed_do_not_wait_and_get_the_default_idle_time_and_longest_wait()
    {
        using var folder = new TempDirectory();
        var options = new DbContextOptionsBuilder<StateDbContext>()
            .UseSqlite($"Data Source={folder.Combine("state.db")};Pooling=False")
            .Options;
        await using var context = new StateDbContext(options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261206004100_Maintenance", TestContext.Current.CancellationToken);
        var id = Guid.NewGuid();
        await context.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO Plans (Id, OwnerSid, Name, RepositoryId, Sources, Excludes, NotOnBattery, NotOnMeteredConnection, IncludeCloudOnlyFiles, Paused, CreatedAt)
            VALUES ({id}, 'S-1-5-21-1', 'Docs', {Guid.NewGuid()}, '[]', '[]', 1, 0, 0, 0, 0)
            """,
            TestContext.Current.CancellationToken);

        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        var plan = await context.Plans.AsNoTracking().SingleAsync(p => p.Id == id, TestContext.Current.CancellationToken);
        Assert.False(plan.WaitForIdle);
        Assert.Equal(10, plan.IdleMinutes);
        Assert.Equal(240, plan.IdleMaxWaitMinutes);
        Assert.True(plan.NotOnBattery);
    }

    [Fact]
    public async Task A_restarted_service_keeps_its_state_and_reapplies_no_migration()
    {
        await using var service = await ServiceTestHost.StartAsync();
        var history = await ReadMigrationHistoryAsync(service.DataDirectory);

        await service.RestartAsync();

        Assert.NotEmpty(history);
        Assert.Equal(history, await ReadMigrationHistoryAsync(service.DataDirectory));
    }

    private static async Task<List<string>> ReadMigrationHistoryAsync(string dataDirectory)
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(dataDirectory, "state.db")};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId";
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }
}
