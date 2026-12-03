using ShadowBackup.Storage;

namespace ShadowBackup.Windows.Tests;

/// <summary>
/// Named <c>$DATA</c> streams through <see cref="WindowsFileSystemMetadata"/> on real NTFS (ADR 0014). Streams are
/// created and read through .NET's own <c>path:name</c> support, independently of the code under test.
/// </summary>
public sealed class AlternateDataStreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Lists_the_named_streams_of_files_and_folders_without_the_main_content()
    {
        using var temp = new TempDirectory();
        var file = temp.Combine("download.txt");
        var folder = temp.Combine("folder");
        var plain = temp.Combine("plain.txt");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(file, "content", Ct);
        await File.WriteAllTextAsync(plain, "content", Ct);
        await File.WriteAllTextAsync(file + ":Zone.Identifier", "zone", Ct);
        await File.WriteAllTextAsync(file + ":empty", "", Ct);
        await File.WriteAllTextAsync(folder + ":folder.meta", "meta", Ct);
        var metadata = WindowsFileSystemMetadata.Instance;

        Assert.Equal(["Zone.Identifier", "empty"], metadata.ListStreams(file).Order(StringComparer.Ordinal));
        Assert.Equal(["folder.meta"], metadata.ListStreams(folder));
        Assert.Empty(metadata.ListStreams(plain));
        Assert.Empty(metadata.ListStreams(temp.Path));
        Assert.ThrowsAny<IOException>(() => metadata.ListStreams(temp.Combine("missing.txt")));
    }

    [Fact]
    public async Task Opens_and_creates_streams_of_files_and_folders()
    {
        using var temp = new TempDirectory();
        var folder = temp.Combine("folder");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(folder + ":existing", "old", Ct);
        var metadata = WindowsFileSystemMetadata.Instance;

        await using (var created = metadata.CreateStream(folder, "existing"))
        {
            await created.WriteAsync("new"u8.ToArray(), Ct);
        }

        using var reader = new StreamReader(metadata.OpenStream(folder, "existing"));
        Assert.Equal("new", await reader.ReadToEndAsync(Ct));
        Assert.ThrowsAny<IOException>(() => metadata.OpenStream(folder, "missing"));
    }

    [Fact]
    public async Task Streams_of_a_read_only_file_on_a_path_longer_than_MAX_PATH_round_trip_with_its_metadata()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        var deep = Path.Combine(source, new string('a', 100), new string('b', 100), new string('c', 100));
        Directory.CreateDirectory(deep);
        var file = Path.Combine(deep, "download.txt");
        await File.WriteAllTextAsync(file, "downloaded", Ct);
        await File.WriteAllTextAsync(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Ct);
        File.SetAttributes(file, FileAttributes.ReadOnly);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        var restored = Path.Combine(temp.Combine("restored", "Documents"), Path.GetRelativePath(source, file));
        Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\n", await File.ReadAllTextAsync(restored + ":Zone.Identifier", Ct));
        TestData.AssertSameMetadata(source, temp.Combine("restored", "Documents"));
        File.SetAttributes(file, FileAttributes.Normal);
        File.SetAttributes(restored, FileAttributes.Normal);
    }
}
