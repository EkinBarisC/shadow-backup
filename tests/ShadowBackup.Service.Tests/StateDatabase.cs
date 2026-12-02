using Microsoft.EntityFrameworkCore;

using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Tests;

/// <summary>Opens a stopped (or running) service's state database directly, to plant what a crash or another account left.</summary>
internal static class StateDatabase
{
    public static StateDbContext Open(string dataDirectory) =>
        new(new DbContextOptionsBuilder<StateDbContext>()
            .UseSqlite($"Data Source={Path.Combine(dataDirectory, "state.db")};Pooling=False")
            .Options);
}
