namespace ShadowBackup.Storage;

/// <summary>
/// The minimal object API the engine uses to reach a Destination (docs/format.md §1, §2).
/// Object names are relative, '/'-separated paths such as <c>keys/&lt;id&gt;</c>; see <see cref="StorageName"/>.
/// </summary>
public interface IStorageBackend
{
    /// <summary>
    /// Atomically stores <paramref name="content"/> under <paramref name="name"/> unless an object with that name exists.
    /// Either the whole object becomes visible or none of it does.
    /// </summary>
    /// <returns><see langword="true"/> if the object was written; <see langword="false"/> if an identical object already existed.</returns>
    /// <exception cref="StorageConflictException">An object with that name exists with different content.</exception>
    Task<bool> PutIfAbsentAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default);

    /// <summary>Reads a whole object.</summary>
    /// <exception cref="StorageObjectNotFoundException">No object has that name.</exception>
    Task<byte[]> GetAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Reads <paramref name="length"/> bytes starting at <paramref name="offset"/>.</summary>
    /// <exception cref="StorageObjectNotFoundException">No object has that name.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The range lies outside the object.</exception>
    Task<byte[]> GetRangeAsync(string name, long offset, int length, CancellationToken cancellationToken = default);

    /// <summary>Lists the names of all objects whose name starts with <paramref name="prefix"/>, in ordinal order.</summary>
    IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken cancellationToken = default);

    /// <summary>Deletes an object. Deleting a missing object is not an error.</summary>
    Task DeleteAsync(string name, CancellationToken cancellationToken = default);
}
