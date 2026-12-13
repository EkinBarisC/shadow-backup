using System.Collections.Concurrent;
using System.Text;

using ShadowBackup.Compression;
using ShadowBackup.FileSystem;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;
using ShadowBackup.Windows;

namespace ShadowBackup.Tests;

/// <summary>
/// Alternate data streams through backup and restore on real NTFS (ADR 0014, docs/format.md §10): named <c>$DATA</c>
/// streams of files and folders are stored as chunk lists like file content, reused with the content of unchanged
/// files, and always written back on restore.
/// </summary>
public sealed class AlternateDataStreamTests
{
    private const string ZoneIdentifier = "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/setup.exe\r\n";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Zone_Identifier_round_trips_byte_for_byte_on_files_and_folders()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp);
        await File.WriteAllTextAsync(Stream(source, "setup.exe", "Zone.Identifier"), ZoneIdentifier, Ct);
        await File.WriteAllBytesAsync(Stream(source, "sub", "folder.meta"), [0, 1, 2, 255], Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        var restored = temp.Combine("restored", "Documents");
        Assert.Equal(ZoneIdentifier, await File.ReadAllTextAsync(Stream(restored, "setup.exe", "Zone.Identifier"), Ct));
        Assert.Equal([0, 1, 2, 255], await File.ReadAllBytesAsync(Stream(restored, "sub", "folder.meta"), Ct));
        TestData.AssertSameTree(source, restored);
        TestData.AssertSameMetadata(source, restored);
    }

    [Fact]
    public async Task Every_named_stream_is_stored_by_name_and_entries_without_streams_have_none()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp);
        var large = TestData.Random(20_000, seed: 7);
        await File.WriteAllTextAsync(Stream(source, "setup.exe", "Zone.Identifier"), ZoneIdentifier, Ct);
        await File.WriteAllBytesAsync(Stream(source, "setup.exe", "large"), large, Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var nodes = await NodesAsync(repository, backup.SnapshotId!);
        var streams = nodes[@"Documents\setup.exe"].Streams!;
        Assert.Equal(["Zone.Identifier", "large"], streams.Select(stream => stream.Name).Order(StringComparer.Ordinal));
        var largeStream = streams.Single(stream => stream.Name == "large");
        Assert.True(largeStream.Content.Count > 1, "A large stream is chunked like file content.");
        Assert.Equal(large, await ReadAsync(repository, largeStream.Content));
        Assert.Null(nodes["Documents"].Streams);
        Assert.Null(nodes[@"Documents\sub"].Streams);
        Assert.Null(nodes[@"Documents\sub\plain.txt"].Streams);
    }

    [Fact]
    public async Task Stream_content_is_deduplicated_with_file_content_and_other_streams()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp);
        await File.WriteAllTextAsync(Path.Combine(source, "zone.txt"), ZoneIdentifier, Ct);
        await File.WriteAllTextAsync(Stream(source, "setup.exe", "Zone.Identifier"), ZoneIdentifier, Ct);
        await File.WriteAllTextAsync(Stream(source, @"sub\plain.txt", "Zone.Identifier"), ZoneIdentifier, Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var nodes = await NodesAsync(repository, backup.SnapshotId!);
        var zone = Assert.Single(nodes[@"Documents\zone.txt"].Content!);
        Assert.Equal([zone], Assert.Single(nodes[@"Documents\setup.exe"].Streams!).Content);
        Assert.Equal([zone], Assert.Single(nodes[@"Documents\sub\plain.txt"].Streams!).Content);
        Assert.Equal((3 * ZoneIdentifier.Length) + "pretend installer".Length + "no streams here".Length, backup.Summary.BytesRead);
    }

    [Fact]
    public async Task An_unchanged_file_reuses_its_parents_streams_without_reading_them()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp);
        await File.WriteAllTextAsync(Stream(source, "setup.exe", "Zone.Identifier"), ZoneIdentifier, Ct);
        var fileSystem = new StreamFileSystem();
        var repository = await InitAsync(fileSystem);
        var first = await repository.BackupAsync(new BackupRequest([source]), Ct);
        fileSystem.Listed.Clear();
        fileSystem.Opened.Clear();

        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(0, second.Summary.BytesRead);
        Assert.Equal(0, second.Summary.BytesAdded);
        Assert.Empty(fileSystem.Opened);
        Assert.DoesNotContain(Path.Combine(source, "setup.exe"), fileSystem.Listed);
        Assert.DoesNotContain(Path.Combine(source, "sub", "plain.txt"), fileSystem.Listed);
        var firstNodes = await NodesAsync(repository, first.SnapshotId!);
        var secondNodes = await NodesAsync(repository, second.SnapshotId!);
        Assert.Equal(firstNodes[@"Documents\setup.exe"].Streams, secondNodes[@"Documents\setup.exe"].Streams, StreamComparer.Instance);
        await repository.RestoreAsync(new RestoreRequest(second.SnapshotId!, temp.Combine("restored")), Ct);
        Assert.Equal(ZoneIdentifier, await File.ReadAllTextAsync(Stream(temp.Combine("restored", "Documents"), "setup.exe", "Zone.Identifier"), Ct));
    }

    [Fact]
    public async Task Adding_or_changing_a_stream_makes_the_file_look_changed()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp);
        await File.WriteAllTextAsync(Stream(source, "setup.exe", "Zone.Identifier"), ZoneIdentifier, Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        var plain = Path.Combine(source, "sub", "plain.txt");
        var setup = Path.Combine(source, "setup.exe");
        var mtimes = (File.GetLastWriteTimeUtc(plain), File.GetLastWriteTimeUtc(setup));
        await Task.Delay(50, Ct); // NTFS change times move in clock ticks of about 16 ms.
        await File.WriteAllTextAsync(plain + ":added", "a new stream", Ct);
        await File.WriteAllTextAsync(setup + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=4\r\n", Ct);
        File.SetLastWriteTimeUtc(plain, mtimes.Item1);
        File.SetLastWriteTimeUtc(setup, mtimes.Item2);

        var second = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await repository.RestoreAsync(new RestoreRequest(second.SnapshotId!, temp.Combine("restored")), Ct);

        var restored = temp.Combine("restored", "Documents");
        Assert.Equal("a new stream", await File.ReadAllTextAsync(Stream(restored, @"sub\plain.txt", "added"), Ct));
        Assert.Equal("[ZoneTransfer]\r\nZoneId=4\r\n", await File.ReadAllTextAsync(Stream(restored, "setup.exe", "Zone.Identifier"), Ct));
    }

    [Fact]
    public async Task A_parent_written_before_streams_were_stored_makes_the_streams_be_read_but_not_the_content()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp);
        await File.WriteAllTextAsync(Stream(source, "setup.exe", "Zone.Identifier"), ZoneIdentifier, Ct);
        var fileSystem = new StreamFileSystem { LikeM1 = true };
        var repository = await InitAsync(fileSystem);
        var m1 = await repository.BackupAsync(new BackupRequest([source]), Ct);
        Assert.Null((await NodesAsync(repository, m1.SnapshotId!))[@"Documents\setup.exe"].Streams);
        fileSystem.LikeM1 = false;

        var m2 = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(ZoneIdentifier.Length, m2.Summary.BytesRead);
        var node = (await NodesAsync(repository, m2.SnapshotId!))[@"Documents\setup.exe"];
        Assert.Equal("Zone.Identifier", Assert.Single(node.Streams!).Name);
        await repository.RestoreAsync(new RestoreRequest(m2.SnapshotId!, temp.Combine("restored")), Ct);
        Assert.Equal(ZoneIdentifier, await File.ReadAllTextAsync(Stream(temp.Combine("restored", "Documents"), "setup.exe", "Zone.Identifier"), Ct));
    }

    [Fact]
    public async Task A_file_whose_streams_cannot_be_read_is_left_out_with_a_warning_and_a_folder_is_kept_without_them()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp);
        await File.WriteAllTextAsync(Stream(source, "setup.exe", "Zone.Identifier"), ZoneIdentifier, Ct);
        await File.WriteAllTextAsync(Stream(source, "sub", "Zone.Identifier"), ZoneIdentifier, Ct);
        var repository = await InitAsync(new StreamFileSystem { RefuseRead = "Zone.Identifier" });

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, backup.Outcome);
        Assert.Equal(
            [Path.Combine(source, "setup.exe"), Path.Combine(source, "sub")],
            backup.Warnings.Select(warning => warning.Path).Order(StringComparer.Ordinal));
        Assert.All(backup.Warnings, warning => Assert.Contains("'Zone.Identifier'", warning.Message, StringComparison.Ordinal));
        var nodes = await NodesAsync(repository, backup.SnapshotId!);
        Assert.DoesNotContain(@"Documents\setup.exe", nodes.Keys);
        Assert.Null(nodes[@"Documents\sub"].Streams);
        Assert.Contains(@"Documents\sub\plain.txt", nodes.Keys);
    }

    [Fact]
    public async Task A_stream_that_cannot_be_written_is_a_warning_for_that_entry_and_the_rest_is_restored()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp);
        await File.WriteAllTextAsync(Stream(source, "setup.exe", "Zone.Identifier"), ZoneIdentifier, Ct);
        await File.WriteAllTextAsync(Stream(source, "setup.exe", "other"), "other stream", Ct);
        var repository = await InitAsync(new StreamFileSystem { RefuseWrite = "Zone.Identifier" });
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, restore.Outcome);
        var warning = Assert.Single(restore.Warnings);
        Assert.Equal(@"Documents\setup.exe", warning.Path);
        Assert.Contains("'Zone.Identifier'", warning.Message, StringComparison.Ordinal);
        var restored = temp.Combine("restored", "Documents");
        Assert.Equal("other stream", await File.ReadAllTextAsync(Stream(restored, "setup.exe", "other"), Ct));
        TestData.AssertSameTree(source, restored);
        TestData.AssertSameMetadata(source, restored);
    }

    [Fact]
    public async Task Prune_keeps_the_stream_content_that_kept_snapshots_use()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp);
        var setup = Path.Combine(source, "setup.exe");
        await File.WriteAllTextAsync(setup + ":Zone.Identifier", "forgotten zone", Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        await Task.Delay(50, Ct);
        await File.WriteAllTextAsync(setup + ":Zone.Identifier", ZoneIdentifier, Ct);
        var kept = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await repository.ForgetAsync(new ForgetRequest(new RetentionPolicy { KeepLast = 1, KeepHourly = 0, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0, KeepYearly = 0 }), Ct);
        var before = await SecurityDescriptorTests.DataBlobCountAsync(repository);

        var prune = await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
        var verify = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);
        var restore = await repository.RestoreAsync(new RestoreRequest(kept.SnapshotId!, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Succeeded, prune.Outcome);
        Assert.Equal(before - 1, await SecurityDescriptorTests.DataBlobCountAsync(repository)); // only the forgotten stream went
        Assert.True(verify.IsIntact, string.Join(Environment.NewLine, verify.Problems));
        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        Assert.Equal(ZoneIdentifier, await File.ReadAllTextAsync(Stream(temp.Combine("restored", "Documents"), "setup.exe", "Zone.Identifier"), Ct));
    }

    [Fact]
    public async Task Verify_reports_missing_stream_content_with_the_entry_that_uses_it()
    {
        using var temp = new TempDirectory();
        var source = CreateSource(temp);
        await File.WriteAllTextAsync(Stream(source, "setup.exe", "Zone.Identifier"), ZoneIdentifier, Ct);
        var backend = new InMemoryStorageBackend();
        var repository = await TestRepository.InitSmallAsync(backend, "pw", Ct);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await backend.DeleteAsync(await SecurityDescriptorTests.PackHoldingAsync(repository, Encoding.UTF8.GetBytes(ZoneIdentifier)), Ct);

        var verify = await repository.VerifyAsync(new VerifyRequest(), Ct);

        Assert.Contains(verify.Problems, problem => problem.Affected.Contains(new VerifyAffected(backup.SnapshotId!, @"Documents\setup.exe")));
    }

    private static string CreateSource(TempDirectory temp)
    {
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "setup.exe"), "pretend installer");
        File.WriteAllText(Path.Combine(source, "sub", "plain.txt"), "no streams here");
        return source;
    }

    /// <summary>The path of stream <paramref name="name"/> of the entry <paramref name="relative"/> below <paramref name="root"/>.</summary>
    private static string Stream(string root, string relative, string name) => $"{Path.Combine(root, relative)}:{name}";

    private static async Task<Repository> InitAsync(IFileSystemMetadata fileSystem)
    {
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        repository.FileSystem = fileSystem;
        return repository;
    }

    /// <summary>Every node of a snapshot by its path in the snapshot.</summary>
    private static async Task<Dictionary<string, TreeNode>> NodesAsync(Repository repository, string snapshotId)
    {
        using var compressor = new ZstdCompressor(3);
        var reader = new BlobReader(repository.Backend, repository.Keys, compressor, await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct));
        var snapshot = await new SnapshotStore(repository.Backend, repository.Keys).ReadAsync(snapshotId, Ct);
        var nodes = new Dictionary<string, TreeNode>(StringComparer.Ordinal);
        var pending = new Stack<(BlobId Tree, string Path)>([(snapshot.Tree, "")]);
        while (pending.TryPop(out var tree))
        {
            foreach (var node in TreeCodec.Decode(tree.Tree, await reader.ReadAsync(tree.Tree, BlobType.Tree, Ct)))
            {
                var path = Path.Join(tree.Path, node.Name);
                nodes.Add(path, node);
                if (node.Subtree is { } subtree)
                {
                    pending.Push((subtree, path));
                }
            }
        }

        return nodes;
    }

    private static async Task<byte[]> ReadAsync(Repository repository, IReadOnlyList<BlobId> content)
    {
        using var compressor = new ZstdCompressor(3);
        var reader = new BlobReader(repository.Backend, repository.Keys, compressor, await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct));
        var bytes = new List<byte>();
        foreach (var id in content)
        {
            bytes.AddRange(await reader.ReadAsync(id, BlobType.Data, Ct));
        }

        return [.. bytes];
    }

    private sealed class StreamComparer : IEqualityComparer<IReadOnlyList<NodeStream>?>
    {
        public static StreamComparer Instance { get; } = new();

        public bool Equals(IReadOnlyList<NodeStream>? x, IReadOnlyList<NodeStream>? y) =>
            (x ?? []).Select(stream => (stream.Name, string.Join(',', stream.Content))).SequenceEqual((y ?? []).Select(stream => (stream.Name, string.Join(',', stream.Content))));

        public int GetHashCode(IReadOnlyList<NodeStream>? obj) => 0;
    }

    /// <summary>
    /// Real NTFS metadata and streams that records which entries had their streams listed or opened, can refuse to read or
    /// write streams by name, and can behave like M1 (no descriptors, no streams).
    /// </summary>
    private sealed class StreamFileSystem : IFileSystemMetadata
    {
        private static readonly WindowsFileSystemMetadata Windows = WindowsFileSystemMetadata.Instance;

        public ConcurrentBag<string> Listed { get; } = [];

        public ConcurrentBag<string> Opened { get; } = [];

        public bool LikeM1 { get; set; }

        public string? RefuseRead { get; init; }

        public string? RefuseWrite { get; init; }

        public FileMetadata Read(string path) => Windows.Read(path);

        public EntryKind Classify(string path, FileAttributes attributes) => Windows.Classify(path, attributes);

        public Stream OpenRead(string path) => Windows.OpenRead(path);

        public byte[]? ReadSecurityDescriptor(string path) => LikeM1 ? null : Windows.ReadSecurityDescriptor(path);

        public void WriteSecurityDescriptor(string path, byte[] descriptor) => Windows.WriteSecurityDescriptor(path, descriptor);

        public IReadOnlyList<string> ListStreams(string path)
        {
            Listed.Add(path);
            return LikeM1 ? [] : Windows.ListStreams(path);
        }

        /// <summary>Sizes for the backup's count and reuse: metadata, so neither recorded as listed nor opened.</summary>
        public IReadOnlyList<NamedStreamSize> ListStreamSizes(string path) => LikeM1 ? [] : Windows.ListStreamSizes(path);

        public Stream OpenStream(string path, string name)
        {
            Opened.Add($"{path}:{name}");
            return name == RefuseRead ? throw new UnauthorizedAccessException("Access is denied.") : Windows.OpenStream(path, name);
        }

        public Stream CreateStream(string path, string name) =>
            name == RefuseWrite ? throw new IOException("The disk is full.") : Windows.CreateStream(path, name);

        public void CreateJunction(string path, string target) => Windows.CreateJunction(path, target);
    }
}
