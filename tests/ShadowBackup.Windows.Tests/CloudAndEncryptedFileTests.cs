using ShadowBackup.Storage;

namespace ShadowBackup.Windows.Tests;

/// <summary>
/// Cloud placeholders, EFS files and "no trace" reads through backup→restore with <see cref="WindowsFileSystemMetadata"/>
/// (ADR 0014). Placeholders are real ones, created in a temp sync root through the Cloud Filter API (<see cref="CloudSyncRoot"/>).
/// </summary>
public sealed class CloudAndEncryptedFileTests
{
    private static readonly DateTime LongAgo = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_cloud_only_placeholder_is_skipped_with_a_warning_and_is_not_downloaded()
    {
        using var temp = new TempDirectory();
        using var cloud = CloudSyncRoot.Create(temp.Combine("OneDrive"));
        var cloudOnly = cloud.AddCloudOnlyFile("in-the-cloud.bin", TestData.Random(10_000, seed: 1));
        await File.WriteAllTextAsync(Path.Combine(cloud.Path, "local.txt"), "local", Ct);
        var attributes = File.GetAttributes(cloudOnly);
        var state = CloudSyncRoot.PlaceholderState(cloudOnly);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([cloud.Path]), Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, backup.Outcome);
        var warning = Assert.Single(backup.Warnings);
        Assert.Equal(cloudOnly, warning.Path);
        Assert.Contains("cloud", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, cloud.Downloads);
        Assert.Equal(attributes, File.GetAttributes(cloudOnly));
        Assert.Equal(state, CloudSyncRoot.PlaceholderState(cloudOnly));
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        Assert.Equal("local", await File.ReadAllTextAsync(temp.Combine("restored", "OneDrive", "local.txt"), Ct));
        Assert.False(File.Exists(temp.Combine("restored", "OneDrive", "in-the-cloud.bin")));
    }

    [Fact]
    public async Task IncludeCloudOnlyFiles_backs_up_a_cloud_only_placeholder_by_downloading_it()
    {
        using var temp = new TempDirectory();
        using var cloud = CloudSyncRoot.Create(temp.Combine("OneDrive"));
        var content = TestData.Random(10_000, seed: 2);
        cloud.AddCloudOnlyFile("in-the-cloud.bin", content);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([cloud.Path]) { IncludeCloudOnlyFiles = true }, Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Empty(backup.Warnings);
        Assert.Equal(1, cloud.Downloads);
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        Assert.Equal(content, await File.ReadAllBytesAsync(temp.Combine("restored", "OneDrive", "in-the-cloud.bin"), Ct));
    }

    [Fact]
    public async Task A_hydrated_placeholder_is_backed_up_as_a_file_and_stays_a_placeholder_in_the_same_state()
    {
        using var temp = new TempDirectory();
        using var cloud = CloudSyncRoot.Create(temp.Combine("OneDrive"));
        var content = TestData.Random(10_000, seed: 3);
        var hydrated = cloud.AddHydratedFile("synced.bin", content);
        File.SetLastAccessTimeUtc(hydrated, LongAgo);
        var attributes = File.GetAttributes(hydrated);
        var state = CloudSyncRoot.PlaceholderState(hydrated);
        Assert.True(attributes.HasFlag(FileAttributes.ReparsePoint), "The test placeholder should be a reparse point.");
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([cloud.Path]), Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(1, backup.Summary.Files);
        Assert.Equal(0, cloud.Downloads);
        Assert.Equal(attributes, File.GetAttributes(hydrated));
        Assert.Equal(state, CloudSyncRoot.PlaceholderState(hydrated));
        Assert.Equal(LongAgo, File.GetLastAccessTimeUtc(hydrated));
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        Assert.Equal(content, await File.ReadAllBytesAsync(temp.Combine("restored", "OneDrive", "synced.bin"), Ct));
    }

    [Fact]
    public async Task An_EFS_encrypted_file_is_skipped_with_a_warning()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        var encrypted = Path.Combine(source, "secret.txt");
        await File.WriteAllTextAsync(encrypted, "secret", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "plain.txt"), "plain", Ct);
        EncryptOrSkip(encrypted);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, backup.Outcome);
        var warning = Assert.Single(backup.Warnings);
        Assert.Equal(encrypted, warning.Path);
        Assert.Contains("EFS", warning.Message, StringComparison.Ordinal);
        Assert.Equal(1, backup.Summary.Files);
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        Assert.Equal("plain", await File.ReadAllTextAsync(temp.Combine("restored", "Documents", "plain.txt"), Ct));
        Assert.False(File.Exists(temp.Combine("restored", "Documents", "secret.txt")));
    }

    [Fact]
    public async Task Backing_up_leaves_the_access_time_and_attributes_of_read_files_unchanged()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        string[] files = [Path.Combine(source, "a.bin"), Path.Combine(source, "sub", "b.bin"), Path.Combine(source, "readonly.bin")];
        for (var i = 0; i < files.Length; i++)
        {
            await File.WriteAllBytesAsync(files[i], TestData.Random(50_000, seed: 10 + i), Ct);
        }

        File.SetAttributes(files[2], FileAttributes.ReadOnly);
        foreach (var file in files)
        {
            File.SetLastAccessTimeUtc(file, LongAgo);
        }

        var attributes = files.Select(File.GetAttributes).ToArray();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(3, backup.Summary.Files);
        Assert.All(files, file => Assert.Equal(LongAgo, File.GetLastAccessTimeUtc(file)));
        Assert.Equal(attributes, files.Select(File.GetAttributes));
    }

    private static void EncryptOrSkip(string path)
    {
        try
        {
            File.Encrypt(path);
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            Assert.Skip($"EFS is not available here: {ex.Message}");
        }

        Assert.SkipUnless(File.GetAttributes(path).HasFlag(FileAttributes.Encrypted), "EFS did not encrypt the test file.");
    }
}
