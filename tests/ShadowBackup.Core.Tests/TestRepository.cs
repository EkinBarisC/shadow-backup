using ShadowBackup.Crypto;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>Creates repositories with cheap key-derivation parameters so tests stay fast.</summary>
internal static class TestRepository
{
    /// <summary>Far below the production floor; only acceptable in tests.</summary>
    public static readonly KdfParameters FastKdf = new(MemoryKiB: 8 * 1024, Iterations: 1, Parallelism: 1);

    public static Task<Repository> InitAsync(IStorageBackend backend, string password, CancellationToken ct) =>
        Repository.InitAsync(backend, Credential.FromPassword(password), FastKdf, ct);
}
