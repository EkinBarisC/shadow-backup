using System.Globalization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Storage;

namespace ShadowBackup.Locks;

/// <summary>
/// Shared and exclusive locks under <c>locks/</c> (docs/format.md §12). The backend has no atomic compare-and-swap,
/// so acquiring is "check, write, check again": a holder that sees a conflict after writing deletes its own lock and
/// backs off. Two racing acquirers may both back off, but never both proceed.
/// </summary>
internal sealed class LockManager(IStorageBackend backend, RepositoryKeys keys, LockEnvironment environment, ILogger? logger = null)
{
    public LockEnvironment Environment => environment;

    /// <summary>
    /// Takes a lock, waiting up to <paramref name="wait"/> while a conflicting one is held. Conflicting locks that are
    /// stale and whose holder is provably gone (same host, dead PID) are removed on the way.
    /// </summary>
    /// <exception cref="RepositoryException"><see cref="RepositoryError.Locked"/> if a conflicting lock is still held after <paramref name="wait"/>.</exception>
    public async Task<RepositoryLock> AcquireAsync(bool exclusive, string operation, TimeSpan wait, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);
        var time = environment.Time;
        var deadline = time.GetUtcNow() + wait;
        while (true)
        {
            var conflict = await FindConflictAsync(exclusive, ownName: null, cancellationToken).ConfigureAwait(false);
            if (conflict is null)
            {
                var now = time.GetUtcNow();
                var document = new LockDocument(exclusive, environment.Host, environment.Pid, operation, now, now);
                var name = await WriteAsync(document, cancellationToken).ConfigureAwait(false);
                try
                {
                    conflict = await FindConflictAsync(exclusive, name, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await backend.DeleteAsync(name, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }

                if (conflict is null)
                {
                    return new RepositoryLock(this, name, document, logger ?? NullLogger.Instance);
                }

                await backend.DeleteAsync(name, CancellationToken.None).ConfigureAwait(false);
            }

            var remaining = deadline - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                throw new RepositoryException(RepositoryError.Locked, Describe(conflict, exclusive));
            }

            await Task.Delay(remaining < environment.PollInterval ? remaining : environment.PollInterval, time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Every lock in the repository, oldest first. Locks that disappear while being read are skipped.</summary>
    /// <exception cref="RepositoryException"><see cref="RepositoryError.Corrupt"/> if a lock fails authentication.</exception>
    public async Task<IReadOnlyList<LockInfo>> ListAsync(CancellationToken cancellationToken)
    {
        var names = new List<string>();
        await foreach (var name in backend.ListAsync(RepositoryLayout.LocksPrefix, cancellationToken).ConfigureAwait(false))
        {
            names.Add(name);
        }

        var locks = new List<LockInfo>(names.Count);
        foreach (var name in names)
        {
            var info = await TryReadAsync(name, cancellationToken).ConfigureAwait(false);
            if (info is not null)
            {
                locks.Add(info);
            }
        }

        return [.. locks.OrderBy(l => l.Created).ThenBy(l => l.Id, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Removes the lock whose ID is <paramref name="idOrPrefix"/> or starts with it. A lock that is not stale is
    /// refused unless <paramref name="force"/> is set, because its holder may still be running.
    /// </summary>
    /// <exception cref="RepositoryException">
    /// <see cref="RepositoryError.LockNotFound"/>, or <see cref="RepositoryError.Locked"/> for a lock that is still being refreshed.
    /// </exception>
    public async Task<LockInfo> RemoveAsync(string idOrPrefix, bool force, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(idOrPrefix);
        var matches = new List<string>();
        if (idOrPrefix.Length > 0 && idOrPrefix.All(char.IsAsciiHexDigit))
        {
            await foreach (var name in backend.ListAsync(RepositoryLayout.LockName(idOrPrefix.ToLowerInvariant()), cancellationToken).ConfigureAwait(false))
            {
                matches.Add(name);
            }
        }

        if (matches.Count != 1)
        {
            throw new RepositoryException(
                RepositoryError.LockNotFound,
                matches.Count == 0 ? $"No lock matches '{idOrPrefix}'." : $"'{idOrPrefix}' matches {matches.Count} locks; give more characters.");
        }

        var info = await TryReadAsync(matches[0], cancellationToken).ConfigureAwait(false)
            ?? throw new RepositoryException(RepositoryError.LockNotFound, $"Lock '{idOrPrefix}' was released in the meantime.");
        if (!info.IsStale && !force)
        {
            throw new RepositoryException(
                RepositoryError.Locked,
                $"Lock {info.Id} is not stale: {Holder(info)} refreshed it at {Timestamp(info.Refreshed)} and may still be running. Force the removal only if you are sure it is not.");
        }

        await backend.DeleteAsync(matches[0], cancellationToken).ConfigureAwait(false);
        return info;
    }

    /// <summary>
    /// For read-only operations (verify) that must not run during a prune but must not write a lock either: waits up to
    /// <paramref name="wait"/> until no exclusive lock that is still being refreshed is held. Never writes or deletes.
    /// A stale exclusive lock is ignored: its holder crashed, and a crashed prune leaves the repository valid.
    /// </summary>
    /// <exception cref="RepositoryException"><see cref="RepositoryError.Locked"/> if such a lock is still held after <paramref name="wait"/>.</exception>
    public async Task WaitWhileExclusivelyLockedAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        var time = environment.Time;
        var deadline = time.GetUtcNow() + wait;
        while (true)
        {
            var conflict = (await ListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(info => info.Exclusive && !info.IsStale);
            if (conflict is null)
            {
                return;
            }

            var remaining = deadline - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                throw new RepositoryException(RepositoryError.Locked, Describe(conflict, wantedExclusive: false));
            }

            await Task.Delay(remaining < environment.PollInterval ? remaining : environment.PollInterval, time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Writes a lock document and returns its object name. Tests use it to plant locks of other holders.</summary>
    internal async Task<string> WriteAsync(LockDocument document, CancellationToken cancellationToken)
    {
        var stored = SealedDocument.Seal(keys.EncKey, ObjectType.Lock, document, FormatJson.Default.LockDocument);
        var name = RepositoryLayout.LockName(RepositoryLayout.ContentId(stored));
        await backend.PutIfAbsentAsync(name, stored, cancellationToken).ConfigureAwait(false);
        return name;
    }

    internal Task DeleteAsync(string name, CancellationToken cancellationToken) => backend.DeleteAsync(name, cancellationToken);

    private async Task<LockInfo?> FindConflictAsync(bool exclusive, string? ownName, CancellationToken cancellationToken)
    {
        LockInfo? conflict = null;
        foreach (var info in await ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (RepositoryLayout.LockName(info.Id) == ownName || (!exclusive && !info.Exclusive))
            {
                continue;
            }

            if (info.IsRemovableAutomatically)
            {
                await backend.DeleteAsync(RepositoryLayout.LockName(info.Id), cancellationToken).ConfigureAwait(false);
                continue;
            }

            conflict ??= info;
        }

        return conflict;
    }

    private async Task<LockInfo?> TryReadAsync(string name, CancellationToken cancellationToken)
    {
        byte[] stored;
        try
        {
            stored = await backend.GetAsync(name, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageObjectNotFoundException)
        {
            return null;
        }

        var document = SealedDocument.Open(name, keys.EncKey, ObjectType.Lock, stored, FormatJson.Default.LockDocument);
        var isStale = environment.Time.GetUtcNow() - document.Refreshed > environment.StaleAfter;
        var isHolderGone = environment.IsThisHost(document.Host) && !environment.IsProcessAlive(document.Pid);
        return new LockInfo(
            name[RepositoryLayout.LocksPrefix.Length..],
            document.Exclusive,
            document.Host,
            document.Pid,
            document.Operation,
            document.Time,
            document.Refreshed,
            isStale,
            isHolderGone);
    }

    private static string Describe(LockInfo conflict, bool wantedExclusive)
    {
        var kind = conflict.Exclusive ? "an exclusive" : "a shared";
        var stale = conflict.IsStale
            ? " The lock looks stale; remove it if its holder has crashed."
            : wantedExclusive && !conflict.Exclusive ? " Wait for it to finish." : " Wait for it to finish, then try again.";
        return $"The repository is locked: {Holder(conflict)} holds {kind} lock for {conflict.Operation} (lock {conflict.Id[..12]}, refreshed {Timestamp(conflict.Refreshed)}).{stale}";
    }

    private static string Holder(LockInfo info) => $"process {info.Pid} on {info.Host}";

    private static string Timestamp(DateTimeOffset time) => time.ToString("u", CultureInfo.InvariantCulture);
}
