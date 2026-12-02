using System.Security.Cryptography;
using System.Text.Json;

using ShadowBackup.Crypto;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>The on-disk layout written by init is a public contract (docs/format.md §2–§6).</summary>
public sealed class RepositoryFormatTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Init_writes_the_marker_a_password_and_a_recovery_key_file_and_an_encrypted_config()
    {
        var backend = new InMemoryStorageBackend();

        var repository = await Repository.InitAsync(backend, Credential.FromPassword("pw"), Ct);

        var names = await backend.ListAsync("", Ct).ToListAsync(Ct);
        Assert.Equal(4, names.Count);
        Assert.Contains("config", names);
        Assert.Contains("shadow-backup.repo", names);

        using var marker = JsonDocument.Parse(await backend.GetAsync("shadow-backup.repo", Ct));
        Assert.Equal("shadow-backup", marker.RootElement.GetProperty("magic").GetString());
        Assert.Equal(1, marker.RootElement.GetProperty("formatVersion").GetInt32());
        Assert.Equal(repository.Id, marker.RootElement.GetProperty("repositoryId").GetGuid());

        var kinds = new List<string>();
        foreach (var keyName in names.Where(n => n.StartsWith("keys/", StringComparison.Ordinal)))
        {
            var keyFileBytes = await backend.GetAsync(keyName, Ct);
            Assert.Equal("keys/" + Convert.ToHexStringLower(SHA256.HashData(keyFileBytes)), keyName);
            using var keyFile = JsonDocument.Parse(keyFileBytes);
            kinds.Add(keyFile.RootElement.GetProperty("kind").GetString()!);
            var kdf = keyFile.RootElement.GetProperty("kdf");
            Assert.Equal("argon2id", kdf.GetProperty("alg").GetString());
            Assert.Equal(262144, kdf.GetProperty("m").GetInt32());
            Assert.Equal(KdfCalibration.ForThisMachine.Iterations, kdf.GetProperty("t").GetInt32());
            Assert.InRange(kdf.GetProperty("t").GetInt32(), 3, KdfCalibration.MaxIterations);
            Assert.Equal(1, kdf.GetProperty("p").GetInt32());
            Assert.Equal(16, kdf.GetProperty("salt").GetBytesFromBase64().Length);
            Assert.Equal(12 + 32 + 16, keyFile.RootElement.GetProperty("wrapped").GetBytesFromBase64().Length);
        }

        Assert.Equal(["password", "recovery"], kinds.Order());

        var config = await backend.GetAsync("config", Ct);
        Assert.Equal(-1, config.AsSpan().IndexOf("fastcdc"u8));
    }

    [Fact]
    public async Task A_key_file_demanding_excessive_memory_is_rejected_without_running_the_kdf()
    {
        var backend = new InMemoryStorageBackend();
        await TestRepository.InitAsync(backend, "pw", Ct);
        foreach (var keyName in await backend.ListAsync("keys/", Ct).ToListAsync(Ct))
        {
            var keyFile = System.Text.Encoding.UTF8.GetString(await backend.GetAsync(keyName, Ct));
            await backend.DeleteAsync(keyName, Ct);
            await backend.PutIfAbsentAsync(keyName, System.Text.Encoding.UTF8.GetBytes(keyFile.Replace("\"m\":8192", "\"m\":2147483647", StringComparison.Ordinal)), Ct);
        }

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(backend, Credential.FromPassword("pw"), Ct));

        Assert.Equal(RepositoryError.Corrupt, error.Error);
    }

    [Fact]
    public async Task A_tampered_config_is_reported_as_corrupt()
    {
        var backend = new InMemoryStorageBackend();
        await TestRepository.InitAsync(backend, "pw", Ct);
        var config = await backend.GetAsync("config", Ct);
        config[^1] ^= 0x01;
        await backend.DeleteAsync("config", Ct);
        await backend.PutIfAbsentAsync("config", config, Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(backend, Credential.FromPassword("pw"), Ct));

        Assert.Equal(RepositoryError.Corrupt, error.Error);
    }
}
