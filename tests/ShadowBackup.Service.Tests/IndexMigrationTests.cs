using Microsoft.EntityFrameworkCore;

using ShadowBackup.Service.Index;

namespace ShadowBackup.Service.Tests;

/// <summary>ADR 0012: the index cache's schema evolves only through its migrations, and they describe the current model.</summary>
public sealed class IndexMigrationTests
{
    [Fact]
    public async Task All_index_migrations_apply_to_an_empty_cache_and_match_the_model()
    {
        using var folder = new TempDirectory();
        var options = new DbContextOptionsBuilder<IndexDbContext>()
            .UseSqlite($"Data Source={folder.Combine("index.db")};Pooling=False")
            .Options;
        await using var context = new IndexDbContext(options);

        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        Assert.False(context.Database.HasPendingModelChanges(), "The index model has changes no migration describes; add a migration.");
    }
}
