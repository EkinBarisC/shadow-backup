using System.Collections.Concurrent;
using System.Text;

using ShadowBackup.Compression;
using ShadowBackup.FileSystem;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Storage;
using ShadowBackup.Windows;

namespace ShadowBackup.Tests;

/// <summary>
/// Security descriptors through backup and restore (ADR 0014, docs/format.md §10), with descriptors supplied by a
/// stand-in <see cref="IFileSystemMetadata"/>. Real NTFS descriptors are covered by ShadowBackup.Windows.Tests.
/// </summary>
public sealed class SecurityDescriptorTests
{
    private static readonly byte[] FileAcl = Encoding.ASCII.GetBytes("file descriptor");
    private static readonly byte[] FolderAcl = Encoding.ASCII.GetBytes("folder descriptor");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Identical_descriptors_are_stored_once()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp, files: 20);
        var (repository, _) = await InitAsync(new FakeDescriptors());

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(20 + 2, await DataBlobCountAsync(repository)); // one chunk per file, plus one blob per distinct descriptor
    }

    [Fact]
    public async Task Restore_does_not_apply_descriptors_unless_asked_and_then_applies_each_entrys_own()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp, files: 2);
        var fake = new FakeDescriptors();
        fake.Descriptors["file1.txt"] = Encoding.ASCII.GetBytes("a different descriptor");
        var (repository, _) = await InitAsync(fake);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var plain = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("plain")), Ct);
        var plainWrites = fake.Written.Count;
        var withAcls = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("acls")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(RunOutcome.Succeeded, plain.Outcome);
        Assert.Equal(0, plainWrites);
        Assert.Equal(RunOutcome.Succeeded, withAcls.Outcome);
        var restored = temp.Combine("acls", "Documents");
        Assert.Equal(
            [
                (restored, "folder descriptor"),
                (Path.Combine(restored, "file0.txt"), "file descriptor"),
                (Path.Combine(restored, "file1.txt"), "a different descriptor"),
            ],
            fake.Written.Select(write => (write.Key, Encoding.ASCII.GetString(write.Value))).OrderBy(write => write.Key, StringComparer.Ordinal));
        TestData.AssertSameTree(source, restored);
        TestData.AssertSameMetadata(source, restored);
    }

    [Fact]
    public async Task A_descriptor_that_cannot_be_applied_is_a_warning_for_that_entry_and_its_content_is_restored()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp, files: 2);
        var fake = new FakeDescriptors { RefuseWrite = "file1.txt" };
        var (repository, _) = await InitAsync(fake);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, restore.Outcome);
        var warning = Assert.Single(restore.Warnings);
        Assert.Equal(@"Documents\file1.txt", warning.Path);
        Assert.Contains("security descriptor", warning.Message, StringComparison.Ordinal);
        Assert.Equal(2, restore.Summary.Files);
        TestData.AssertSameTree(source, temp.Combine("restored", "Documents"));
    }

    [Fact]
    public async Task The_descriptor_is_read_again_for_a_file_reused_unchanged_from_the_parent()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp, files: 1);
        var fake = new FakeDescriptors();
        var (repository, _) = await InitAsync(fake);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        fake.Descriptors["file0.txt"] = Encoding.ASCII.GetBytes("changed descriptor");

        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await repository.RestoreAsync(new RestoreRequest(second.SnapshotId!, temp.Combine("restored")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(0, second.Summary.BytesRead);
        Assert.Equal("changed descriptor", Encoding.ASCII.GetString(fake.Written[temp.Combine("restored", "Documents", "file0.txt")]));
    }

    [Fact]
    public async Task A_descriptor_that_cannot_be_read_is_a_warning_and_the_file_is_backed_up_without_it()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp, files: 2);
        var fake = new FakeDescriptors { RefuseRead = "file1.txt" };
        var (repository, _) = await InitAsync(fake);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, backup.Outcome);
        var warning = Assert.Single(backup.Warnings);
        Assert.Equal(Path.Combine(source, "file1.txt"), warning.Path);
        Assert.Contains("security descriptor", warning.Message, StringComparison.Ordinal);
        Assert.Equal(2, backup.Summary.Files);
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        Assert.DoesNotContain(temp.Combine("restored", "Documents", "file1.txt"), fake.Written.Keys);
        TestData.AssertSameTree(source, temp.Combine("restored", "Documents"));
    }

    [Fact]
    public async Task Without_platform_descriptors_nothing_is_stored_or_applied()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp, files: 3);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        repository.FileSystem = PortableFileSystemMetadata.Instance;

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(3, await DataBlobCountAsync(repository));
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
    }

    [Fact]
    public async Task Prune_keeps_the_descriptors_that_kept_snapshots_use()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp, files: 2);
        var fake = new FakeDescriptors();
        var (repository, _) = await InitAsync(fake);
        fake.Descriptors["file0.txt"] = Encoding.ASCII.GetBytes("forgotten descriptor");
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        fake.Descriptors.Clear();
        var kept = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await repository.ForgetAsync(new ForgetRequest(new RetentionPolicy { KeepLast = 1, KeepHourly = null, KeepDaily = null, KeepWeekly = null, KeepMonthly = null }), Ct);
        var before = await DataBlobCountAsync(repository);

        var prune = await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
        var verify = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(kept.SnapshotId!, temp.Combine("restored")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(RunOutcome.Succeeded, prune.Outcome);
        Assert.Equal(before - 1, await DataBlobCountAsync(repository)); // only the forgotten descriptor went
        Assert.True(verify.IsIntact, string.Join(Environment.NewLine, verify.Problems));
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        Assert.Equal(3, fake.Written.Count);
    }

    [Fact]
    public async Task Verify_reports_a_missing_descriptor_with_the_entry_that_uses_it()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp, files: 1);
        var fake = new FakeDescriptors();
        fake.Descriptors["file0.txt"] = Encoding.ASCII.GetBytes("only here");
        var (repository, backend) = await InitAsync(fake);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var pack = await PackHoldingAsync(repository, Encoding.ASCII.GetBytes("only here"));
        await backend.DeleteAsync(pack, Ct);

        var verify = await repository.VerifyAsync(new VerifyRequest(), Ct);

        Assert.Contains(verify.Problems, problem => problem.Affected.Contains(new VerifyAffected(backup.SnapshotId!, @"Documents\file0.txt")));
    }

    private static string CreateSource(TempDirectory temp, int files)
    {
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        for (var i = 0; i < files; i++)
        {
            File.WriteAllText(Path.Combine(source, $"file{i}.txt"), $"content of file {i}");
        }

        return source;
    }

    private static async Task<(Repository Repository, IStorageBackend Backend)> InitAsync(FakeDescriptors fake)
    {
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        repository.FileSystem = fake;
        return (repository, backend);
    }

    private static async Task<int> DataBlobCountAsync(Repository repository)
    {
        using var compressor = new ZstdCompressor(3);
        var index = await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct);
        return index.Packs.Values.SelectMany(blobs => blobs).Where(blob => blob.Type == BlobType.Data).Select(blob => blob.Id).Distinct().Count();
    }

    /// <summary>The name of the pack holding the data blob with <paramref name="plaintext"/>.</summary>
    private static async Task<string> PackHoldingAsync(Repository repository, byte[] plaintext)
    {
        using var compressor = new ZstdCompressor(3);
        var index = await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct);
        var reader = new BlobReader(repository.Backend, repository.Keys, compressor, index);
        foreach (var (pack, blobs) in index.Packs)
        {
            foreach (var blob in blobs.Where(blob => blob.Type == BlobType.Data))
            {
                if ((await reader.ReadAsync(blob.Id, BlobType.Data, Ct)).AsSpan().SequenceEqual(plaintext))
                {
                    return RepositoryLayout.PackName(pack);
                }
            }
        }

        throw new InvalidOperationException("No pack holds that blob.");
    }

    /// <summary>Real NTFS metadata, with descriptors by file name (folders and other files get a default) and recorded writes.</summary>
    private sealed class FakeDescriptors : IFileSystemMetadata
    {
        public ConcurrentDictionary<string, byte[]> Descriptors { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, byte[]> Written { get; } = new(StringComparer.Ordinal);

        public string? RefuseRead { get; init; }

        public string? RefuseWrite { get; init; }

        public FileMetadata Read(string path) => WindowsFileSystemMetadata.Instance.Read(path);

        public EntryKind Classify(string path, FileAttributes attributes) => WindowsFileSystemMetadata.Instance.Classify(path, attributes);

        public byte[]? ReadSecurityDescriptor(string path) =>
            Path.GetFileName(path) == RefuseRead ? throw new UnauthorizedAccessException("Access is denied.")
            : Descriptors.TryGetValue(Path.GetFileName(path), out var descriptor) ? descriptor
            : Directory.Exists(path) ? FolderAcl
            : FileAcl;

        public void WriteSecurityDescriptor(string path, byte[] descriptor)
        {
            if (Path.GetFileName(path) == RefuseWrite)
            {
                throw new UnauthorizedAccessException("This security ID may not be assigned as the owner of this object.");
            }

            Written[path] = descriptor;
        }

        public void CreateJunction(string path, string target) => WindowsFileSystemMetadata.Instance.CreateJunction(path, target);
    }
}
