using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>Changing the password and rotating the recovery key only touch key files (docs/format.md §4.2–§4.3).</summary>
public sealed class KeyManagementTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task After_a_password_change_the_new_password_opens_and_the_old_one_does_not()
    {
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitAsync(backend, "old pw", Ct);

        await repository.ChangePasswordAsync(Credential.FromPassword("new pw"), TestRepository.FastKdf, Ct);

        var opened = await Repository.OpenAsync(backend, Credential.FromPassword("new pw"), Ct);
        Assert.Equal(repository.Id, opened.Id);
        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(backend, Credential.FromPassword("old pw"), Ct));
        Assert.Equal(RepositoryError.WrongCredential, error.Error);
    }

    [Fact]
    public async Task A_password_change_touches_only_the_password_key_file()
    {
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitAsync(backend, "old pw", Ct);
        var before = await SnapshotAsync(backend);

        await repository.ChangePasswordAsync(Credential.FromPassword("new pw"), TestRepository.FastKdf, Ct);

        var after = await SnapshotAsync(backend);
        var removed = before.Keys.Except(after.Keys).ToList();
        var added = after.Keys.Except(before.Keys).ToList();
        Assert.Single(removed);
        Assert.Single(added);
        Assert.All([.. removed, .. added], name => Assert.StartsWith("keys/", name, StringComparison.Ordinal));
        Assert.All(before.Keys.Intersect(after.Keys), name => Assert.Equal(before[name], after[name]));
        await Repository.OpenAsync(backend, Credential.FromRecoveryKey(repository.InitialRecoveryKey!), Ct);
    }

    [Fact]
    public async Task A_forgotten_password_can_be_replaced_after_opening_with_the_recovery_key()
    {
        var backend = new InMemoryStorageBackend();
        var created = await TestRepository.InitAsync(backend, "forgotten", Ct);
        var recovered = await Repository.OpenAsync(backend, Credential.FromRecoveryKey(created.InitialRecoveryKey!), Ct);

        await recovered.ChangePasswordAsync(Credential.FromPassword("fresh"), TestRepository.FastKdf, Ct);

        await Repository.OpenAsync(backend, Credential.FromPassword("fresh"), Ct);
        await Assert.ThrowsAsync<RepositoryException>(() => Repository.OpenAsync(backend, Credential.FromPassword("forgotten"), Ct));
    }

    [Fact]
    public async Task A_recovery_key_is_not_accepted_as_a_new_password()
    {
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitAsync(backend, "pw", Ct);

        await Assert.ThrowsAsync<ArgumentException>(
            () => repository.ChangePasswordAsync(Credential.FromRecoveryKey(RecoveryKey.Generate()), TestRepository.FastKdf, Ct));
    }

    [Fact]
    public async Task Rotating_the_recovery_key_invalidates_the_old_one_and_keeps_the_password()
    {
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitAsync(backend, "pw", Ct);
        var oldKey = repository.InitialRecoveryKey!;
        var before = await SnapshotAsync(backend);

        var newKey = await repository.RotateRecoveryKeyAsync(TestRepository.FastKdf, Ct);

        Assert.NotEqual(oldKey.ToDisplayString(), newKey.ToDisplayString());
        await Repository.OpenAsync(backend, Credential.FromRecoveryKey(newKey.ToDisplayString()), Ct);
        await Repository.OpenAsync(backend, Credential.FromPassword("pw"), Ct);
        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(backend, Credential.FromRecoveryKey(oldKey), Ct));
        Assert.Equal(RepositoryError.WrongCredential, error.Error);

        var after = await SnapshotAsync(backend);
        Assert.Equal(before.Count, after.Count);
        Assert.All(after.Keys.Where(name => !name.StartsWith("keys/", StringComparison.Ordinal)), name => Assert.Equal(before[name], after[name]));
    }

    [Fact]
    public async Task The_recovery_key_can_be_rotated_after_opening_with_it()
    {
        var backend = new InMemoryStorageBackend();
        var created = await TestRepository.InitAsync(backend, "pw", Ct);
        var opened = await Repository.OpenAsync(backend, Credential.FromRecoveryKey(created.InitialRecoveryKey!), Ct);

        var newKey = await opened.RotateRecoveryKeyAsync(TestRepository.FastKdf, Ct);

        await Repository.OpenAsync(backend, Credential.FromRecoveryKey(newKey), Ct);
        Assert.Single(await KindsAsync(backend), kind => kind == "recovery");
    }

    private static async Task<List<string>> KindsAsync(InMemoryStorageBackend backend)
    {
        var kinds = new List<string>();
        await foreach (var name in backend.ListAsync("keys/", Ct))
        {
            using var document = System.Text.Json.JsonDocument.Parse(await backend.GetAsync(name, Ct));
            kinds.Add(document.RootElement.GetProperty("kind").GetString()!);
        }

        return kinds;
    }

    private static async Task<Dictionary<string, string>> SnapshotAsync(InMemoryStorageBackend backend)
    {
        var objects = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var name in backend.ListAsync("", Ct))
        {
            objects[name] = Convert.ToHexString(await backend.GetAsync(name, Ct));
        }

        return objects;
    }
}
