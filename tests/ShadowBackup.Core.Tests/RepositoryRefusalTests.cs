using System.Text;

using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class RepositoryRefusalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Init_refuses_an_existing_repository_and_leaves_it_openable()
    {
        var backend = new InMemoryStorageBackend();
        var original = await TestRepository.InitAsync(backend, "first", Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(() => TestRepository.InitAsync(backend, "second", Ct));

        Assert.Equal(RepositoryError.AlreadyARepository, error.Error);
        var reopened = await Repository.OpenAsync(backend, Credential.FromPassword("first"), Ct);
        Assert.Equal(original.Id, reopened.Id);
    }

    [Fact]
    public async Task Init_refuses_a_destination_that_holds_unrelated_files()
    {
        var backend = new InMemoryStorageBackend();
        await backend.PutIfAbsentAsync("holiday/photo.jpg", "not a backup"u8.ToArray(), Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(() => TestRepository.InitAsync(backend, "pw", Ct));

        Assert.Equal(RepositoryError.DestinationNotEmpty, error.Error);
        Assert.Equal(["holiday/photo.jpg"], await backend.ListAsync("", Ct).ToListAsync(Ct));
    }

    [Fact]
    public async Task Open_refuses_a_destination_without_a_repository()
    {
        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(new InMemoryStorageBackend(), Credential.FromPassword("pw"), Ct));

        Assert.Equal(RepositoryError.NotARepository, error.Error);
    }

    [Fact]
    public async Task Open_refuses_a_repository_with_an_unsupported_format_version()
    {
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitAsync(backend, "pw", Ct);
        await RewriteMarkerAsync(backend, $$"""{"magic":"shadow-backup","formatVersion":2,"repositoryId":"{{repository.Id}}"}""");

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(backend, Credential.FromPassword("pw"), Ct));

        Assert.Equal(RepositoryError.UnsupportedFormat, error.Error);
        Assert.Contains("2", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_refuses_a_marker_from_another_program()
    {
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitAsync(backend, "pw", Ct);
        await RewriteMarkerAsync(backend, $$"""{"magic":"something-else","formatVersion":1,"repositoryId":"{{repository.Id}}"}""");

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(backend, Credential.FromPassword("pw"), Ct));

        Assert.Equal(RepositoryError.NotARepository, error.Error);
    }

    private static async Task RewriteMarkerAsync(InMemoryStorageBackend backend, string json)
    {
        await backend.DeleteAsync("shadow-backup.repo", Ct);
        await backend.PutIfAbsentAsync("shadow-backup.repo", Encoding.UTF8.GetBytes(json), Ct);
    }
}
