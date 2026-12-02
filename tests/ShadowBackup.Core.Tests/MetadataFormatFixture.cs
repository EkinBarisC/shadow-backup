using System.Security.AccessControl;
using System.Text;

using ShadowBackup.Compression;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Pipelines;
using ShadowBackup.Runs;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>
/// The second committed format-v1 fixture (<c>Fixtures/repository-v1-metadata</c>): a v1 repository whose snapshots carry
/// the descriptive properties M2 added (docs/format.md §10, §11, §15): <c>securityDescriptor</c> and <c>streams</c> on
/// nodes, <c>ownerSid</c> and <c>shadowCopy</c> on snapshots. Like the first fixture it is frozen: it is regenerated only
/// for a deliberate new format version, never to make a failing test pass.
/// </summary>
internal static class MetadataFormatFixture
{
    public const string Password = "format-v1-metadata-fixture";

    public static readonly Guid RepositoryId = Guid.Parse("3c9e5a41-7b2d-4f60-8e13-a2b4c6d8e0f2");

    /// <summary>The fixture's master secret (bytes 101..132).</summary>
    public static byte[] MasterSecret() => [.. Enumerable.Range(101, 32).Select(i => (byte)i)];

    public const string Host = "FIXTURE-HOST";

    public const string SourcePath = @"C:\Users\fixture\Documents";

    /// <summary>A made-up account SID recorded as the snapshots' owner.</summary>
    public const string OwnerSid = "S-1-5-21-1000000001-2000000002-3000000003-1001";

    /// <summary>Descriptors in SDDL (owner, group, DACL) given to the fixture's entries; well-known SIDs only.</summary>
    public const string FolderSddl = "O:BAG:SYD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)";

    public const string FileSddl = "O:BAG:SYD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;0x1200a9;;;BU)";

    /// <summary><c>private.txt</c>'s descriptor in the first kept snapshot, and in the second.</summary>
    public static readonly string[] PrivateSddl = ["O:SYG:SYD:P(A;;FA;;;SY)", "O:BAG:SYD:P(A;;FA;;;SY)(A;;FR;;;BA)"];

    /// <summary>The alternate data stream recorded on <c>sub\download.txt</c>.</summary>
    public const string StreamName = "Zone.Identifier";

    public const string StreamText = "[ZoneTransfer]\r\nZoneId=3\r\n";

    public static string CommittedPath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "repository-v1-metadata");

    /// <summary>Environment variable naming an empty folder to write this fixture into (see <see cref="MetadataFormatFixtureTests"/>).</summary>
    public const string WriteVariable = "SHADOW_BACKUP_WRITE_METADATA_FIXTURE";

    private static readonly DateTime BaseTime = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    public static byte[] Binary(string sddl)
    {
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    public static Task<Repository> OpenCopyAsync(TempDirectory temp, CancellationToken ct) =>
        TestRepository.OpenAsync(new LocalFileSystemBackend(FormatFixture.CopyTo(CommittedPath, temp.Combine("repo"))), Password, ct);

    /// <summary>The descriptors the fixture's entries were given, for backing up or comparing what restore applies.</summary>
    public static DescriptorFileSystem Descriptors(int snapshotNumber)
    {
        var fileSystem = new DescriptorFileSystem(Binary(FileSddl), Binary(FolderSddl));
        fileSystem.Descriptors["private.txt"] = Binary(PrivateSddl[snapshotNumber - 1]);
        return fileSystem;
    }

    /// <summary>The source folder for snapshot 1 or 2; only <c>private.txt</c>'s content and descriptor differ.</summary>
    public static void CreateSource(string root, int snapshotNumber)
    {
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "readme.txt"), string.Concat(Enumerable.Repeat("Shadow Backup format v1 metadata fixture.\r\n", 100)), Encoding.UTF8);
        File.WriteAllText(Path.Combine(root, "private.txt"), $"private, version {snapshotNumber}\r\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(root, "sub", "download.txt"), "downloaded\r\n", Encoding.UTF8);
        var entries = TestData.Walk(root).OrderBy(entry => Path.GetRelativePath(root, entry.FullName), StringComparer.Ordinal).ToList();
        entries.Add(new DirectoryInfo(root));
        for (var i = 0; i < entries.Count; i++)
        {
            entries[i].CreationTimeUtc = BaseTime.AddHours(i);
            entries[i].LastWriteTimeUtc = BaseTime.AddHours(i).AddMinutes(30);
        }
    }

    /// <summary>
    /// Writes the fixture into the empty folder <paramref name="output"/>: two backups of <see cref="CreateSource"/> with
    /// <see cref="Descriptors"/>, each then rewritten as a later writer records them (a <see cref="StreamName"/> stream on
    /// <c>sub\download.txt</c>; <see cref="Host"/>, <see cref="SourcePath"/>, <see cref="OwnerSid"/> and
    /// <c>shadowCopy</c> on the snapshot), and a prune with threshold 0 that drops what the rewrite replaced.
    /// </summary>
    public static async Task GenerateAsync(string output, TempDirectory temp, CancellationToken ct)
    {
        var repository = await Repository.InitAsync(
            new LocalFileSystemBackend(output), Credential.FromPassword(Password), TestRepository.FastKdf, TestRepository.SmallConfig, RepositoryId, MasterSecret(), ct);
        var store = new SnapshotStore(repository.Backend, repository.Keys);
        string? parent = null;
        for (var snapshotNumber = 1; snapshotNumber <= 2; snapshotNumber++)
        {
            var source = temp.Combine($"v{snapshotNumber}", "Documents");
            CreateSource(source, snapshotNumber);
            repository.FileSystem = Descriptors(snapshotNumber);
            var backup = await repository.BackupAsync(new BackupRequest([source]) { Tags = [snapshotNumber == 1 ? "first" : "second"] }, ct);
            Assert.Equal(RunOutcome.Succeeded, backup.Outcome);

            var snapshot = await store.ReadAsync(backup.SnapshotId!, ct);
            var tree = await AddStreamAsync(repository, snapshot.Tree, ct);
            parent = await store.WriteAsync(
                snapshot with { Tree = tree, Host = Host, Paths = [SourcePath], Parent = parent, OwnerSid = OwnerSid, ShadowCopy = true }, ct);
            await repository.Backend.DeleteAsync(RepositoryLayout.SnapshotName(backup.SnapshotId!), ct);
        }

        await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, ct);
    }

    /// <summary>Rewrites the trees down to <c>Documents\sub\download.txt</c>, giving that file the fixture's stream.</summary>
    private static async Task<BlobId> AddStreamAsync(Repository repository, BlobId root, CancellationToken ct)
    {
        using var compressor = new ZstdCompressor(3);
        var index = await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, ct);
        var reader = new BlobReader(repository.Backend, repository.Keys, compressor, index);
        using var scope = new PipelineScope(ct);
        await using var writer = BlobWriter.Start(
            repository.Backend, repository.Keys, () => new ZstdCompressor(3), index, repository.Config.PackTargetSize, scope, BackupPipelineOptions.Default);
        var stream = await await writer.AddAsync(BlobType.Data, Encoding.UTF8.GetBytes(StreamText));

        async Task<BlobId> RewriteAsync(BlobId tree, string[] path)
        {
            var nodes = TreeCodec.Decode(tree, await reader.ReadAsync(tree, BlobType.Tree, ct)).ToList();
            var i = nodes.FindIndex(node => node.Name == path[0]);
            nodes[i] = path.Length == 1
                ? nodes[i] with { Streams = [new NodeStream(StreamName, [stream])] }
                : nodes[i] with { Subtree = await RewriteAsync(nodes[i].Subtree!.Value, path[1..]) };
            return await await writer.AddAsync(BlobType.Tree, TreeCodec.Encode(nodes));
        }

        var rewritten = await RewriteAsync(root, ["Documents", "sub", "download.txt"]);
        await writer.CompleteAsync();
        return rewritten;
    }
}
