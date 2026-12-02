using System.Security.Cryptography;
using System.Text.Json;

using ShadowBackup.Chunking;
using ShadowBackup.Compression;
using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Runs;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup;

/// <summary>
/// An open, encrypted Repository: the single facade over the storage engine.
/// Obtain one with <see cref="InitAsync(IStorageBackend, Credential, CancellationToken)"/> or <see cref="OpenAsync"/>.
/// </summary>
public sealed class Repository
{
    private Repository(IStorageBackend backend, Guid id, RepositoryKeys keys, RepositoryConfig config)
    {
        Backend = backend;
        Id = id;
        Keys = keys;
        Config = config;
    }

    /// <summary>The repository ID from the marker.</summary>
    public Guid Id { get; }

    /// <summary>The repository format version.</summary>
    public int FormatVersion => Config.FormatVersion;

    internal IStorageBackend Backend { get; }

    internal RepositoryKeys Keys { get; }

    internal RepositoryConfig Config { get; }

    /// <summary>Creates a new repository on an empty destination, protected by <paramref name="credential"/>.</summary>
    /// <exception cref="RepositoryException">
    /// <see cref="RepositoryError.AlreadyARepository"/> or <see cref="RepositoryError.DestinationNotEmpty"/>.
    /// </exception>
    public static Task<Repository> InitAsync(IStorageBackend backend, Credential credential, CancellationToken cancellationToken = default) =>
        InitAsync(backend, credential, KdfParameters.Default, RepositoryConfig.Default, cancellationToken);

    /// <summary>Like the public overload, but with explicit key-derivation parameters and config (tests use cheap or small ones).</summary>
    internal static async Task<Repository> InitAsync(
        IStorageBackend backend,
        Credential credential,
        KdfParameters kdf,
        RepositoryConfig config,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(config);
        await EnsureEmptyDestinationAsync(backend, cancellationToken).ConfigureAwait(false);

        var id = Guid.NewGuid();
        var masterSecret = RepositoryKeys.NewMasterSecret();
        try
        {
            var keys = RepositoryKeys.Derive(masterSecret, id);

            // The marker is written last: until it exists the destination is not a repository,
            // so an interrupted init never leaves something that looks like one.
            var keyFile = KeyFile.Create(credential, masterSecret, kdf, DateTimeOffset.UtcNow);
            await backend.PutIfAbsentAsync(RepositoryLayout.KeyName(RepositoryLayout.ContentId(keyFile)), keyFile, cancellationToken).ConfigureAwait(false);

            var configPlaintext = JsonSerializer.SerializeToUtf8Bytes(config, FormatJson.Default.RepositoryConfig);
            await backend.PutIfAbsentAsync(RepositoryLayout.ConfigName, Envelope.Seal(keys.EncKey, ObjectType.Config, configPlaintext), cancellationToken).ConfigureAwait(false);

            var marker = new RepositoryMarker(RepositoryMarker.ExpectedMagic, RepositoryLayout.FormatVersion, id);
            await backend.PutIfAbsentAsync(RepositoryLayout.MarkerName, JsonSerializer.SerializeToUtf8Bytes(marker, FormatJson.Default.RepositoryMarker), cancellationToken).ConfigureAwait(false);

            return new Repository(backend, id, keys, config);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterSecret);
        }
    }

    /// <summary>Opens an existing repository with a password or recovery key.</summary>
    /// <exception cref="RepositoryException">
    /// <see cref="RepositoryError.NotARepository"/>, <see cref="RepositoryError.UnsupportedFormat"/>,
    /// <see cref="RepositoryError.WrongCredential"/> or <see cref="RepositoryError.Corrupt"/>.
    /// </exception>
    public static async Task<Repository> OpenAsync(IStorageBackend backend, Credential credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(credential);

        var marker = await ReadMarkerAsync(backend, cancellationToken).ConfigureAwait(false);

        byte[]? masterSecret = null;
        await foreach (var name in backend.ListAsync(RepositoryLayout.KeysPrefix, cancellationToken).ConfigureAwait(false))
        {
            var document = KeyFile.Parse(name, await backend.GetAsync(name, cancellationToken).ConfigureAwait(false));
            masterSecret = KeyFile.TryUnwrap(document, credential);
            if (masterSecret is not null)
            {
                break;
            }
        }

        if (masterSecret is null)
        {
            throw new RepositoryException(RepositoryError.WrongCredential, "Wrong password.");
        }

        try
        {
            var keys = RepositoryKeys.Derive(masterSecret, marker.RepositoryId);
            var sealedConfig = await backend.GetAsync(RepositoryLayout.ConfigName, cancellationToken).ConfigureAwait(false);
            if (!Envelope.TryOpen(keys.EncKey, ObjectType.Config, sealedConfig, out var configPlaintext))
            {
                throw new RepositoryException(RepositoryError.Corrupt, "The repository config failed authentication.");
            }

            var config = ParseDocument(RepositoryLayout.ConfigName, configPlaintext, FormatJson.Default.RepositoryConfig);
            EnsureSupportedFormat(config.FormatVersion);
            return new Repository(backend, marker.RepositoryId, keys, config);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterSecret);
        }
    }

    /// <summary>
    /// Backs up <see cref="BackupRequest.Sources"/> into a new Snapshot. The snapshot becomes visible only after every
    /// pack and index it references is durable. Unreadable files become warnings; a failure to write to the
    /// repository fails the run and leaves no snapshot.
    /// </summary>
    /// <exception cref="RepositoryException"><see cref="RepositoryError.InvalidSource"/> or <see cref="RepositoryError.Corrupt"/>.</exception>
    public async Task<BackupResult> BackupAsync(BackupRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var compressor = CreateCompressor();
        var index = await RepositoryIndex.LoadAsync(Backend, Keys, compressor, cancellationToken).ConfigureAwait(false);
        var writer = new BlobWriter(Backend, Keys, compressor, index, Config.PackTargetSize);
        var run = new BackupRun(new Chunker(Keys.GearSeed, Config.Chunker), writer, new SnapshotStore(Backend, Keys));
        return await run.RunAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restores a whole Snapshot into an empty or new target folder, verifying every blob it reads.</summary>
    /// <exception cref="RepositoryException">
    /// <see cref="RepositoryError.SnapshotNotFound"/>, <see cref="RepositoryError.TargetNotEmpty"/> or <see cref="RepositoryError.Corrupt"/>.
    /// </exception>
    public async Task<RestoreResult> RestoreAsync(RestoreRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var compressor = CreateCompressor();
        var index = await RepositoryIndex.LoadAsync(Backend, Keys, compressor, cancellationToken).ConfigureAwait(false);
        var run = new RestoreRun(new BlobReader(Backend, Keys, compressor, index), new SnapshotStore(Backend, Keys));
        return await run.RunAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private ZstdCompressor CreateCompressor() =>
        Config.Compression.Alg == "zstd"
            ? new ZstdCompressor(Config.Compression.Level)
            : throw new RepositoryException(RepositoryError.Corrupt, $"The repository config names an unsupported compression '{Config.Compression.Alg}'.");

    private static async Task EnsureEmptyDestinationAsync(IStorageBackend backend, CancellationToken cancellationToken)
    {
        await foreach (var name in backend.ListAsync(RepositoryLayout.MarkerName, cancellationToken).ConfigureAwait(false))
        {
            if (name == RepositoryLayout.MarkerName)
            {
                throw new RepositoryException(RepositoryError.AlreadyARepository, "The destination already holds a repository.");
            }
        }

        await foreach (var name in backend.ListAsync("", cancellationToken).ConfigureAwait(false))
        {
            throw new RepositoryException(
                RepositoryError.DestinationNotEmpty,
                $"The destination is not empty and is not a repository (it contains '{name}'). Choose an empty folder.");
        }
    }

    private static async Task<RepositoryMarker> ReadMarkerAsync(IStorageBackend backend, CancellationToken cancellationToken)
    {
        byte[] stored;
        try
        {
            stored = await backend.GetAsync(RepositoryLayout.MarkerName, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageObjectNotFoundException ex)
        {
            throw new RepositoryException(RepositoryError.NotARepository, "The destination does not hold a repository.", ex);
        }

        var marker = ParseDocument(RepositoryLayout.MarkerName, stored, FormatJson.Default.RepositoryMarker);
        if (marker.Magic != RepositoryMarker.ExpectedMagic)
        {
            throw new RepositoryException(RepositoryError.NotARepository, $"'{RepositoryLayout.MarkerName}' does not belong to a Shadow Backup repository.");
        }

        EnsureSupportedFormat(marker.FormatVersion);
        return marker;
    }

    private static void EnsureSupportedFormat(int formatVersion)
    {
        if (formatVersion != RepositoryLayout.FormatVersion)
        {
            throw new RepositoryException(
                RepositoryError.UnsupportedFormat,
                $"The repository uses format version {formatVersion}; this program supports only version {RepositoryLayout.FormatVersion}.");
        }
    }

    private static T ParseDocument<T>(string name, ReadOnlySpan<byte> utf8, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return FormatJson.Parse(utf8, typeInfo);
        }
        catch (JsonException ex)
        {
            throw new RepositoryException(RepositoryError.Corrupt, $"'{name}' is malformed.", ex);
        }
    }
}
