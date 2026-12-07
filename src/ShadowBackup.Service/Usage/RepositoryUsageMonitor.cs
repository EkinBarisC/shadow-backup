using System.Collections.Concurrent;

using Google.Protobuf.WellKnownTypes;

using Microsoft.Data.Sqlite;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Feed;
using ShadowBackup.Service.Index;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.State;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Usage;

/// <summary>The free and total space of a destination.</summary>
internal sealed record DestinationSpace(long FreeBytes, long TotalBytes);

/// <summary>Reads a destination's free and total space; tests replace it to fake a nearly full disk.</summary>
internal interface IDestinationSpace
{
    /// <summary>The space of the disk or share holding <paramref name="path"/>; <see langword="null"/> when it cannot be read.</summary>
    DestinationSpace? Measure(string path);
}

/// <summary><see cref="IDestinationSpace"/> from Windows (<c>GetDiskFreeSpaceEx</c>), for a local path or a connected share.</summary>
internal sealed class WindowsDestinationSpace : IDestinationSpace
{
    public DestinationSpace? Measure(string path) => DiskSpace.Of(path) is { } space ? new DestinationSpace(space.FreeBytes, space.TotalBytes) : null;
}

/// <summary>
/// Each repository's usage (<c>Repositories.GetUsage</c>): the bytes of its files on the destination, the destination's
/// free and total space, and the deduplicated logical size of its snapshots, in all and per owning account (from the
/// index cache, so it needs no key). <see cref="SnapshotIndexer"/> measures a repository after each reconcile: when the
/// service starts, when the repository is added, and after each backup, forget and prune of it. The last measurement is
/// kept in memory and served with its time; each new one is published on the feed. While the repository's index is
/// building (<see cref="SetIndexBuilding"/>) its usage says so: the logical size then counts only the snapshots indexed.
/// </summary>
internal sealed partial class RepositoryUsageMonitor(
    IServiceScopeFactory scopes, IndexStore index, IDestinationSpace space, ServiceEvents events, TimeProvider time, ILogger<RepositoryUsageMonitor> logger)
{
    private readonly ConcurrentDictionary<Guid, Measurement> _measured = new();
    private readonly ConcurrentDictionary<Guid, byte> _indexBuilding = new();

    /// <summary>
    /// Records whether repository <paramref name="repositoryId"/>'s index is building, and tells the feed its usage
    /// changed when it is measured; <see langword="false"/> when that was known already.
    /// </summary>
    public bool SetIndexBuilding(Guid repositoryId, bool building)
    {
        var changed = building ? _indexBuilding.TryAdd(repositoryId, 0) : _indexBuilding.TryRemove(repositoryId, out _);
        if (changed && _measured.ContainsKey(repositoryId))
        {
            Publish(repositoryId);
        }

        return changed;
    }

    /// <summary>Measures repository <paramref name="repositoryId"/> again and tells the feed; forgets it when it is no longer registered.</summary>
    public async Task MeasureAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        RepositoryRegistration? registration;
        await using var scope = scopes.CreateAsyncScope();
        var registered = scope.ServiceProvider.GetRequiredService<RegisteredRepositories>();
        registration = await registered.FindAsync(repositoryId.ToString("D"), cancellationToken).ConfigureAwait(false);
        if (registration is null || registration.Id != repositoryId)
        {
            _measured.TryRemove(repositoryId, out _);
            return;
        }

        _measured.TryGetValue(repositoryId, out var previous);
        var stored = previous?.StoredBytes ?? 0;
        var destination = previous?.Space;
        var error = string.Empty;
        try
        {
            using var connection = registered.ConnectDestination(registration);
            stored = StoredBytes(connection.Path);
            destination = space.Measure(connection.Path) ?? destination;
        }
        catch (Exception ex) when (RunCoordinator.ExpectedFailure(ex, registration) is { } message)
        {
            error = message;
            LogUnreachable(logger, registration.Name, message);
        }

        var (all, byOwner) = LogicalSizes(repositoryId, previous);
        var measurement = new Measurement(stored, destination, all, byOwner, time.GetUtcNow(), error);
        _measured[repositoryId] = measurement;
        Publish(repositoryId);
    }

    /// <summary>The usage of <paramref name="repositoryId"/> as <paramref name="ownerFilter"/> sees it (every snapshot for <see langword="null"/>).</summary>
    public RepositoryUsage UsageOf(Guid repositoryId, string? ownerFilter) =>
        _measured.TryGetValue(repositoryId, out var measurement)
            ? For(repositoryId, measurement, ownerFilter)
            : new RepositoryUsage { RepositoryId = repositoryId.ToString("D"), IndexBuilding = _indexBuilding.ContainsKey(repositoryId) };

    /// <summary>Every measured repository's usage as <paramref name="ownerFilter"/> sees it.</summary>
    public IEnumerable<RepositoryUsage> Measured(string? ownerFilter) =>
        _measured.OrderBy(pair => pair.Key).Select(pair => For(pair.Key, pair.Value, ownerFilter)).ToList();

    private void Publish(Guid repositoryId)
    {
        if (_measured.TryGetValue(repositoryId, out var measurement))
        {
            events.PublishEach(ownerFilter => new ServiceEvent { RepositoryUsageChanged = For(repositoryId, measurement, ownerFilter) });
        }
    }

    private RepositoryUsage For(Guid repositoryId, Measurement measurement, string? ownerFilter)
    {
        var usage = measurement.For(repositoryId, ownerFilter);
        usage.IndexBuilding = _indexBuilding.ContainsKey(repositoryId);
        return usage;
    }

    /// <summary>The bytes of every file under the repository's folder.</summary>
    private static long StoredBytes(string path) =>
        new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 })
            .Sum(file => file.Length);

    private (long All, Dictionary<string, long> ByOwner) LogicalSizes(Guid repositoryId, Measurement? previous)
    {
        try
        {
            using var reader = index.Read();
            var byOwner = reader.SnapshotOwners(repositoryId)
                .ToDictionary(owner => owner, owner => reader.LogicalSize(repositoryId, owner), StringComparer.OrdinalIgnoreCase);
            return (reader.LogicalSize(repositoryId, ownerFilter: null), byOwner);
        }
        catch (SqliteException ex)
        {
            // The cache failed (and is rebuilt if damaged): keep what was known.
            LogLogicalSizeUnknown(logger, repositoryId, ex.Message);
            index.ReportFailure();
            return (previous?.LogicalBytes ?? 0, previous?.LogicalByOwner ?? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The usage of repository '{Repository}' could not be measured on its destination: {Reason}")]
    private static partial void LogUnreachable(ILogger logger, string repository, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The logical size of repository {RepositoryId} could not be read from the index cache: {Reason}")]
    private static partial void LogLogicalSizeUnknown(ILogger logger, Guid repositoryId, string reason);

    private sealed record Measurement(
        long StoredBytes, DestinationSpace? Space, long LogicalBytes, Dictionary<string, long> LogicalByOwner, DateTimeOffset MeasuredAt, string Error)
    {
        public RepositoryUsage For(Guid repositoryId, string? ownerFilter) => new()
        {
            RepositoryId = repositoryId.ToString("D"),
            StoredBytes = StoredBytes,
            LogicalBytes = ownerFilter is null ? LogicalBytes : LogicalByOwner.GetValueOrDefault(ownerFilter),
            FreeBytes = Space?.FreeBytes ?? 0,
            TotalBytes = Space?.TotalBytes ?? 0,
            MeasuredAt = Timestamp.FromDateTimeOffset(MeasuredAt),
            Error = Error,
        };
    }
}
