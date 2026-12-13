using System.Net;
using System.Security.Cryptography;

using Microsoft.EntityFrameworkCore;

using ShadowBackup.Storage;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.State;

/// <summary>
/// The repositories registered with the service, and the one way the service opens them: with the DPAPI-protected
/// master key it stored at registration, so no password is needed (scheduled runs, maintenance).
/// </summary>
internal sealed class RegisteredRepositories(StateDbContext db, KeyProtector protector, IStorageInterceptor? interceptor = null)
{
    /// <summary>The registration named <paramref name="nameOrId"/> (its name, case-insensitive, or its ID), if any.</summary>
    public async Task<RepositoryRegistration?> FindAsync(string nameOrId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nameOrId);
        var trimmed = nameOrId.Trim();
        if (Guid.TryParse(trimmed, out var id)
            && await db.Repositories.FindAsync([id], cancellationToken).ConfigureAwait(false) is { } byId)
        {
            return byId;
        }

        return await db.Repositories.SingleOrDefaultAsync(r => r.Name == trimmed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Every registration, by name.</summary>
    public async Task<List<RepositoryRegistration>> ListAsync(CancellationToken cancellationToken) =>
        [.. (await db.Repositories.ToListAsync(cancellationToken).ConfigureAwait(false)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Opens a registered repository with its stored master key, connecting its share with the stored credential.
    /// Its storage is always reached as the service account (<see cref="ServiceAccountBackend"/>), even from code that
    /// impersonates a client. Dispose the result at the end of the run: it zeroes the key and disconnects the share.
    /// </summary>
    /// <exception cref="StoredKeyMissingException">The key was forgotten.</exception>
    /// <exception cref="CryptographicException">The stored key cannot be unprotected on this machine and install.</exception>
    /// <exception cref="StorageConnectionException">The share cannot be reached or refuses the credential.</exception>
    /// <exception cref="RepositoryException">The destination no longer holds this repository, or it is damaged.</exception>
    public async Task<OpenedRepository> OpenAsync(RepositoryRegistration registration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (registration.ProtectedMasterKey is null)
        {
            throw StoredKeyMissingException.For(registration.Name);
        }

        var backend = ConnectBackend(CurrentPath(registration), ShareCredentialOf(registration));
        try
        {
            var masterKey = protector.Unprotect(registration.ProtectedMasterKey);
            try
            {
                // Always as the service, also inside a restore that impersonates its caller.
                var repository = await Repository.OpenWithMasterKeyAsync(new ServiceAccountBackend(interceptor?.Wrap(backend) ?? backend), masterKey, cancellationToken).ConfigureAwait(false);
                if (repository.Id != registration.Id)
                {
                    repository.Dispose();
                    throw new RepositoryException(
                        RepositoryError.NotARepository,
                        $"The destination {registration.Path} now holds another repository ({repository.Id}), not '{registration.Name}' ({registration.Id}).");
                }

                return new OpenedRepository(repository, backend as IDisposable);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
            }
        }
        catch
        {
            (backend as IDisposable)?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Records the volume a local or external destination lives on (<see cref="RepositoryRegistration.VolumeId"/>), if
    /// not recorded yet; returns whether it is known now. A share has none.
    /// </summary>
    public static bool CaptureVolume(RepositoryRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (registration.VolumeId is null && registration.DestinationKind != DestinationKind.Smb && VolumeLocation.Of(registration.Path) is { } location)
        {
            registration.VolumeId = location.VolumeId;
            registration.PathOnVolume = location.PathOnVolume;
        }

        return registration.VolumeId is not null;
    }

    /// <summary>
    /// Where the destination is reached now: through its volume's current drive letter or mounted folder when its volume
    /// is known and connected (an external disk may come back with another letter), else its registered path.
    /// </summary>
    public static string CurrentPath(RepositoryRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return registration.VolumeId is { } volume
            && new VolumeLocation(volume, registration.PathOnVolume ?? string.Empty).CurrentPath() is { } current
            ? current
            : registration.Path;
    }

    /// <summary>
    /// The storage backend for a destination: the SMB backend for a UNC path, connected with <paramref name="shareCredential"/>
    /// (or the computer account), else the local backend.
    /// </summary>
    public static IStorageBackend ConnectBackend(string path, NetworkCredential? shareCredential) =>
        SmbStorageBackend.IsUncPath(path) ? SmbStorageBackend.Connect(path, shareCredential) : new LocalFileSystemBackend(path);

    /// <summary>
    /// Reaches a registered repository's destination folder without its key, connecting its share with the stored
    /// credential (usage is measured this way). Dispose the result to disconnect the share.
    /// </summary>
    /// <exception cref="StorageConnectionException">The share cannot be reached or refuses the credential.</exception>
    public DestinationConnection ConnectDestination(RepositoryRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var path = CurrentPath(registration);
        return new DestinationConnection(path, ConnectBackend(path, ShareCredentialOf(registration)) as IDisposable);
    }

    /// <summary>The share credential stored with <paramref name="registration"/>, if any.</summary>
    public NetworkCredential? ShareCredentialOf(RepositoryRegistration registration)
    {
        if (registration.ProtectedShareCredential is null)
        {
            return null;
        }

        var (userName, password) = protector.UnprotectShareCredential(registration.ProtectedShareCredential);
        return new NetworkCredential(userName, password);
    }
}

/// <summary>A repository the service opened with its stored key. Disposing it zeroes the key and disconnects the share.</summary>
internal sealed class OpenedRepository(Repository repository, IDisposable? connection) : IDisposable
{
    public Repository Repository { get; } = repository;

    public void Dispose()
    {
        Repository.Dispose();
        connection?.Dispose();
    }
}

/// <summary>A registered repository's destination folder, reachable until disposed (its share stays connected).</summary>
internal sealed class DestinationConnection(string path, IDisposable? connection) : IDisposable
{
    /// <summary>The folder the repository is in, as reached now.</summary>
    public string Path { get; } = path;

    public void Dispose() => connection?.Dispose();
}

/// <summary>The service holds no key for a registered repository: it was forgotten.</summary>
internal sealed class StoredKeyMissingException : Exception
{
    public StoredKeyMissingException()
    {
    }

    public StoredKeyMissingException(string message)
        : base(message)
    {
    }

    public StoredKeyMissingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public static StoredKeyMissingException For(string repositoryName) =>
        new($"The service no longer holds the key of repository '{repositoryName}' (it was forgotten). Add the repository again with its password to store it.");
}
