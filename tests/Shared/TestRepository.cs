using ShadowBackup.Crypto;
using ShadowBackup.Format;
using ShadowBackup.Storage;
using ShadowBackup.Windows;

namespace ShadowBackup.Testing;

/// <summary>Creates repositories with cheap key-derivation parameters so tests stay fast.</summary>
internal static class TestRepository
{
    /// <summary>Far below the production floor; only acceptable in tests.</summary>
    public static readonly KdfParameters FastKdf = new(MemoryKiB: 8 * 1024, Iterations: 1, Parallelism: 1);

    public static Task<Repository> InitAsync(IStorageBackend backend, string password, CancellationToken ct) =>
        WithWindowsMetadata(Repository.InitAsync(backend, Credential.FromPassword(password), FastKdf, RepositoryConfig.Default, ct));

    /// <summary>
    /// Small chunks (min 256 B, avg 1 KiB, max 4 KiB) and 16 KiB packs, so small test files span many chunks and packs.
    /// The format is the same; only the parameters in the config differ.
    /// </summary>
    public static readonly RepositoryConfig SmallConfig = RepositoryConfig.Default with
    {
        Chunker = new ChunkerConfig("fastcdc", Min: 256, Avg: 1024, Max: 4096),
        PackTargetSize = 16 * 1024,
    };

    public static Task<Repository> InitSmallAsync(IStorageBackend backend, string password, CancellationToken ct) =>
        WithWindowsMetadata(Repository.InitAsync(backend, Credential.FromPassword(password), FastKdf, SmallConfig, ct));

    /// <summary>Opens a repository the way the CLI does on Windows: with the ShadowBackup.Windows metadata provider.</summary>
    public static Task<Repository> OpenAsync(IStorageBackend backend, string password, CancellationToken ct) =>
        WithWindowsMetadata(Repository.OpenAsync(backend, Credential.FromPassword(password), ct));

    /// <summary>The CLI's setup on Windows: change time, file IDs and junctions come from ShadowBackup.Windows.</summary>
    public static async Task<Repository> WithWindowsMetadata(Task<Repository> repository)
    {
        var opened = await repository;
        opened.FileSystem = WindowsFileSystemMetadata.Instance;
        return opened;
    }
}
