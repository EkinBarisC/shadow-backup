using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class RecoveryKeyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Repository_opens_with_the_recovery_key_shown_at_init()
    {
        var backend = new InMemoryStorageBackend();
        var created = await TestRepository.InitAsync(backend, "pw", Ct);
        var shown = created.InitialRecoveryKey!.ToDisplayString();

        var opened = await Repository.OpenAsync(backend, Credential.FromRecoveryKey(shown), Ct);

        Assert.Equal(created.Id, opened.Id);
    }

    [Fact]
    public void A_recovery_key_is_shown_as_eight_groups_of_base32()
    {
        var shown = RecoveryKey.Generate().ToDisplayString();

        Assert.Matches("^[A-Z2-7]{7}(-[A-Z2-7]{7}){7}$", shown);
    }

    [Fact]
    public void Parsing_ignores_case_spacing_and_commonly_confused_digits()
    {
        var shown = RecoveryKey.Generate().ToDisplayString();
        var retyped = shown.Replace('-', ' ').ToLowerInvariant().Replace('o', '0').Replace('i', '1').Replace('b', '8');

        Assert.Equal(shown, RecoveryKey.Parse(retyped).ToDisplayString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(62)]
    public void A_single_mistyped_character_is_caught_by_the_checksum(int position)
    {
        var shown = RecoveryKey.Generate().ToDisplayString();
        var typo = shown[position] == 'A' ? 'B' : 'A';
        var mistyped = string.Concat(shown.AsSpan(0, position), [typo], shown.AsSpan(position + 1));

        var error = Assert.Throws<FormatException>(() => Credential.FromRecoveryKey(mistyped));

        Assert.Contains("mistyped", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ABCDEFG-HIJKLMN")]
    [InlineData("not a key at all, but long enough to be fifty-six chars!")]
    public void Text_that_is_not_a_recovery_key_is_rejected(string text) =>
        Assert.Throws<FormatException>(() => RecoveryKey.Parse(text));

    [Fact]
    public async Task Another_repositorys_recovery_key_fails_with_WrongCredential()
    {
        var backend = new InMemoryStorageBackend();
        await TestRepository.InitAsync(backend, "pw", Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(backend, Credential.FromRecoveryKey(RecoveryKey.Generate()), Ct));

        Assert.Equal(RepositoryError.WrongCredential, error.Error);
        Assert.Contains("recovery key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_recovery_key_is_not_a_password()
    {
        var backend = new InMemoryStorageBackend();
        var created = await TestRepository.InitAsync(backend, "pw", Ct);

        var error = await Assert.ThrowsAsync<RepositoryException>(
            () => Repository.OpenAsync(backend, Credential.FromPassword(created.InitialRecoveryKey!.ToDisplayString()), Ct));

        Assert.Equal(RepositoryError.WrongCredential, error.Error);
    }
}
