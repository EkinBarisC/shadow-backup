using ShadowBackup.Compression;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>
/// Format v1 is frozen (docs/format.md): a repository written when M1 shipped must open, list, verify and restore with
/// every later build. If one of these tests fails, the change broke compatibility with existing repositories; fix the
/// change, not the fixture.
/// </summary>
public sealed class FormatFixtureTests
{
    private const string FirstSnapshot = "0e07f19fc56881f49aaf5ac5096195d77ebc441da5511bfd2afdef5ba2d860b5";
    private const string SecondSnapshot = "ea4a5da6f48bc69e582c9379f92e5e6d12c2a832b742322b28fe6f5dfa1e48ee";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_fixture_opens_with_its_password_and_its_recovery_key()
    {
        using var temp = new TempDirectory();
        var path = FormatFixture.CopyTo(temp.Combine("repo"));

        var withPassword = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(FormatFixture.Password), Ct);
        var withRecoveryKey = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromRecoveryKey(FormatFixture.RecoveryKey), Ct);

        Assert.Equal(1, withPassword.FormatVersion);
        Assert.Equal(FormatFixture.RepositoryId, withPassword.Id);
        Assert.Equal(TestRepository.SmallConfig, withPassword.Config);
        Assert.Equal(FormatFixture.RepositoryId, withRecoveryKey.Id);
    }

    [Fact]
    public async Task The_fixture_lists_its_two_snapshots_with_their_recorded_details()
    {
        using var temp = new TempDirectory();
        var repository = await FormatFixture.OpenCopyAsync(temp, Ct);

        var snapshots = await repository.ListSnapshotsAsync(cancellationToken: Ct);

        Assert.Equal([FirstSnapshot, SecondSnapshot], snapshots.Select(snapshot => snapshot.Id));
        Assert.All(snapshots, snapshot =>
        {
            Assert.Equal(FormatFixture.Host, snapshot.Host);
            Assert.Equal([FormatFixture.SourcePath], snapshot.Paths);
            Assert.Null(snapshot.Plan);
            Assert.Equal(RunOutcome.Succeeded, snapshot.Outcome);
        });
        Assert.Equal(["first"], snapshots[0].Tags);
        Assert.Equal(["second"], snapshots[1].Tags);
        Assert.NotNull(snapshots[0].Parent); // the forgotten scratch snapshot: a dangling parent is valid
        Assert.Equal(FirstSnapshot, snapshots[1].Parent);
    }

    [Fact]
    public async Task The_fixture_lists_the_files_of_a_snapshot()
    {
        using var temp = new TempDirectory();
        var repository = await FormatFixture.OpenCopyAsync(temp, Ct);

        var listing = await repository.ListTreeAsync(new TreeListRequest(SecondSnapshot) { Path = "Documents", Recursive = true }, Ct);

        Assert.Equal(
            [@"Documents\Archive", @"Documents\latest", @"Documents\readme.txt", @"Documents\report.bin",
             @"Documents\sub", @"Documents\sub\added.txt", @"Documents\sub\notes.txt", @"Documents\sub\photo.jpg"],
            listing.Entries.Select(entry => entry.Path).Order(StringComparer.Ordinal));
        Assert.Equal(40_000, listing.Entries.Single(entry => entry.Path == @"Documents\report.bin").Size);
    }

    [Fact]
    public async Task The_fixture_verifies_intact_reading_all_data()
    {
        using var temp = new TempDirectory();
        var repository = await FormatFixture.OpenCopyAsync(temp, Ct);

        var result = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);

        Assert.True(result.IsIntact, string.Join(Environment.NewLine, result.Problems));
        Assert.Equal(2, result.Summary.Snapshots);
        Assert.Equal(0, result.Summary.UnreferencedPacks);
    }

    [Theory]
    [InlineData(1, FirstSnapshot)]
    [InlineData(2, SecondSnapshot)]
    public async Task The_fixture_restores_each_snapshot_exactly(int snapshotNumber, string snapshotId)
    {
        using var temp = new TempDirectory();
        TestData.SkipUnlessSymlinksAreSupported(temp.Path);
        var repository = await FormatFixture.OpenCopyAsync(temp, Ct);
        var expected = temp.Combine("expected", "Documents");
        Assert.True(FormatFixture.CreateSource(expected, snapshotNumber));

        var result = await repository.RestoreAsync(new RestoreRequest(snapshotId, temp.Combine("restored")), Ct);

        Assert.True(result.Outcome == RunOutcome.Succeeded, string.Join(Environment.NewLine, result.Warnings));
        var restored = temp.Combine("restored", "Documents");
        TestData.AssertSameTree(expected, restored);
        TestData.AssertSameMetadata(expected, restored);
        Assert.Equal(@"D:\Archive", new DirectoryInfo(Path.Combine(restored, "Archive")).LinkTarget);
        Assert.True(TestData.IsJunction(Path.Combine(restored, "Archive")));
        Assert.Equal(@"sub\notes.txt", new FileInfo(Path.Combine(restored, "latest")).LinkTarget);
    }

    [Fact]
    public async Task This_build_encodes_the_fixture_trees_and_chunks_its_data_exactly_as_stored()
    {
        // Tree encoding: decoding each stored tree and encoding it again gives the same bytes and Blob ID.
        using var temp = new TempDirectory();
        var fixture = await FormatFixture.OpenCopyAsync(temp, Ct);
        using var compressor = new ZstdCompressor(3);
        var fixtureIndex = await RepositoryIndex.LoadAsync(fixture.Backend, fixture.Keys, compressor, Ct);
        var reader = new BlobReader(fixture.Backend, fixture.Keys, compressor, fixtureIndex);
        var trees = 0;
        foreach (var (_, snapshot) in await new SnapshotStore(fixture.Backend, fixture.Keys).ReadAllAsync(Ct))
        {
            trees += await AssertReencodesAsync(reader, snapshot.Tree);
        }

        // Chunking and Blob IDs: backing up the same content with the fixture's keys yields the same data blobs.
        var fresh = await Repository.InitAsync(
            new InMemoryStorageBackend(), Credential.FromPassword("pw"), TestRepository.FastKdf, TestRepository.SmallConfig,
            FormatFixture.RepositoryId, FormatFixture.MasterSecret(), Ct);
        foreach (var snapshotNumber in new[] { 1, 2 })
        {
            var source = temp.Combine($"v{snapshotNumber}", "Documents");
            FormatFixture.CreateSource(source, snapshotNumber);
            await fresh.BackupAsync(new BackupRequest([source]), Ct);
        }

        var freshIndex = await RepositoryIndex.LoadAsync(fresh.Backend, fresh.Keys, compressor, Ct);
        Assert.True(trees > 0);
        Assert.Equal(DataBlobs(fixtureIndex), DataBlobs(freshIndex));
    }

    private static async Task<int> AssertReencodesAsync(BlobReader reader, BlobId id)
    {
        var plaintext = await reader.ReadAsync(id, BlobType.Tree, Ct);
        var nodes = TreeCodec.Decode(id, plaintext);
        Assert.Equal(plaintext, TreeCodec.Encode(nodes));
        var count = 1;
        foreach (var subtree in nodes.Where(node => node.Subtree is not null).Select(node => node.Subtree!.Value))
        {
            count += await AssertReencodesAsync(reader, subtree);
        }

        return count;
    }

    private static List<string> DataBlobs(RepositoryIndex index) =>
        [.. index.Packs.Values.SelectMany(blobs => blobs).Where(blob => blob.Type == BlobType.Data)
            .Select(blob => blob.Id.ToString()).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>
    /// Writes a new fixture when <c>SHADOW_BACKUP_WRITE_FIXTURE</c> names an empty folder; skipped otherwise. Only for a
    /// deliberate new format version: copy the output to <c>Fixtures/repository-v1</c> (or a new folder) and update the
    /// constants above and in <see cref="FormatFixture"/>.
    /// </summary>
    [Fact]
    public async Task Generate_fixture()
    {
        var output = Environment.GetEnvironmentVariable(FormatFixture.WriteVariable);
        Assert.SkipWhen(string.IsNullOrEmpty(output), $"Set {FormatFixture.WriteVariable} to an empty folder to write a new fixture.");
        using var temp = new TempDirectory();
        Directory.CreateDirectory(output!);

        var recoveryKey = await FormatFixture.GenerateAsync(output!, temp, Ct);

        await File.WriteAllTextAsync(output + ".recovery-key.txt", recoveryKey, Ct);
    }
}
