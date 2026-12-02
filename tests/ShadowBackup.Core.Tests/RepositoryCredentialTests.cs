using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class RepositoryCredentialTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Repository_opens_with_the_password_it_was_initialized_with()
    {
        var backend = new InMemoryStorageBackend();
        var created = await TestRepository.InitAsync(backend, "correct horse battery staple", Ct);

        var opened = await Repository.OpenAsync(backend, Credential.FromPassword("correct horse battery staple"), Ct);

        Assert.Equal(created.Id, opened.Id);
        Assert.Equal(1, opened.FormatVersion);
    }

    [Fact]
    public async Task Opening_with_a_wrong_password_fails_with_WrongCredential()
    {
        var backend = new InMemoryStorageBackend();
        await TestRepository.InitAsync(backend, "correct horse battery staple", Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(backend, Credential.FromPassword("Correct horse battery staple"), Ct));

        Assert.Equal(RepositoryError.WrongCredential, error.Error);
    }

    [Fact]
    public async Task A_password_opens_regardless_of_its_unicode_normalization_form()
    {
        var backend = new InMemoryStorageBackend();
        await TestRepository.InitAsync(backend, "café", Ct);

        var opened = await Repository.OpenAsync(backend, Credential.FromPassword("café"), Ct);

        Assert.NotEqual(Guid.Empty, opened.Id);
    }
}
