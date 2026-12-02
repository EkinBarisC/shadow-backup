using ShadowBackup.Compression;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Snapshots;

namespace ShadowBackup.Tests;

/// <summary>
/// The second frozen fixture: a format-v1 repository whose snapshots carry M2's descriptive properties
/// (<see cref="MetadataFormatFixture"/>). Every later build must read, verify, restore and prune it. If one of these tests
/// fails, the change broke compatibility with existing repositories; fix the change, not the fixture.
/// </summary>
public sealed class MetadataFormatFixtureTests
{
    private const string FirstSnapshot = "36a0c038993571e3cfae322cd04bd32efc399f2e8a95f7a74181de086263a1ea";
    private const string SecondSnapshot = "99f320e15812b84b8fd35f9e4611d73697a449568fb88624107f6b5f8de13aba";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_fixture_lists_its_snapshots_with_their_owner_and_shadow_copy_flag()
    {
        using var temp = new TempDirectory();
        var repository = await MetadataFormatFixture.OpenCopyAsync(temp, Ct);

        var snapshots = await repository.ListSnapshotsAsync(cancellationToken: Ct);

        Assert.Equal([FirstSnapshot, SecondSnapshot], snapshots.Select(snapshot => snapshot.Id));
        Assert.All(snapshots, snapshot =>
        {
            Assert.Equal(MetadataFormatFixture.OwnerSid, snapshot.OwnerSid);
            Assert.True(snapshot.ShadowCopy);
            Assert.Equal(MetadataFormatFixture.Host, snapshot.Host);
            Assert.Equal([MetadataFormatFixture.SourcePath], snapshot.Paths);
        });
        Assert.Equal(FirstSnapshot, snapshots[1].Parent);
    }

    [Fact]
    public async Task The_fixture_verifies_intact_reading_all_data()
    {
        using var temp = new TempDirectory();
        var repository = await MetadataFormatFixture.OpenCopyAsync(temp, Ct);

        var result = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);

        Assert.True(result.IsIntact, string.Join(Environment.NewLine, result.Problems));
        Assert.Equal(2, result.Summary.Snapshots);
        Assert.Equal(0, result.Summary.UnreferencedPacks);
    }

    [Theory]
    [InlineData(1, FirstSnapshot)]
    [InlineData(2, SecondSnapshot)]
    public async Task The_fixture_restores_contents_and_metadata_and_applies_no_descriptor_by_default(int snapshotNumber, string snapshotId)
    {
        using var temp = new TempDirectory();
        var repository = await MetadataFormatFixture.OpenCopyAsync(temp, Ct);
        var recorder = MetadataFormatFixture.Descriptors(snapshotNumber);
        repository.FileSystem = recorder;
        var expected = temp.Combine("expected", "Documents");
        MetadataFormatFixture.CreateSource(expected, snapshotNumber);

        var result = await repository.RestoreAsync(new RestoreRequest(snapshotId, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        Assert.Empty(result.Warnings);
        Assert.Equal(
            MetadataFormatFixture.StreamText,
            await File.ReadAllTextAsync(temp.Combine("restored", "Documents", "sub", "download.txt") + ":" + MetadataFormatFixture.StreamName, Ct));
        Assert.Empty(recorder.Written);
        TestData.AssertSameTree(expected, temp.Combine("restored", "Documents"));
        TestData.AssertSameMetadata(expected, temp.Combine("restored", "Documents"));
    }

    [Theory]
    [InlineData(1, FirstSnapshot)]
    [InlineData(2, SecondSnapshot)]
    public async Task The_fixture_restores_each_entrys_stored_descriptor_when_asked(int snapshotNumber, string snapshotId)
    {
        using var temp = new TempDirectory();
        var repository = await MetadataFormatFixture.OpenCopyAsync(temp, Ct);
        var recorder = MetadataFormatFixture.Descriptors(snapshotNumber);
        repository.FileSystem = recorder;

        await repository.RestoreAsync(new RestoreRequest(snapshotId, temp.Combine("restored")) { RestoreSecurityDescriptors = true }, Ct);

        var root = temp.Combine("restored", "Documents");
        Assert.Equal(
            [
                (root, MetadataFormatFixture.FolderSddl),
                (Path.Combine(root, "private.txt"), MetadataFormatFixture.PrivateSddl[snapshotNumber - 1]),
                (Path.Combine(root, "readme.txt"), MetadataFormatFixture.FileSddl),
                (Path.Combine(root, "sub"), MetadataFormatFixture.FolderSddl),
                (Path.Combine(root, "sub", "download.txt"), MetadataFormatFixture.FileSddl),
            ],
            recorder.Written.OrderBy(write => write.Key, StringComparer.Ordinal).Select(write => (write.Key, Sddl(write.Value))));
    }

    [Fact]
    public async Task This_build_encodes_the_fixture_trees_exactly_as_stored()
    {
        using var temp = new TempDirectory();
        var fixture = await MetadataFormatFixture.OpenCopyAsync(temp, Ct);
        using var compressor = new ZstdCompressor(3);
        var reader = new BlobReader(fixture.Backend, fixture.Keys, compressor, await RepositoryIndex.LoadAsync(fixture.Backend, fixture.Keys, compressor, Ct));
        var nodes = new List<TreeNode>();
        foreach (var (_, snapshot) in await new SnapshotStore(fixture.Backend, fixture.Keys).ReadAllAsync(Ct))
        {
            var pending = new Stack<BlobId>([snapshot.Tree]);
            while (pending.TryPop(out var id))
            {
                var plaintext = await reader.ReadAsync(id, BlobType.Tree, Ct);
                var decoded = TreeCodec.Decode(id, plaintext);
                Assert.Equal(plaintext, TreeCodec.Encode(decoded));
                nodes.AddRange(decoded);
                foreach (var subtree in decoded.Where(node => node.Subtree is not null))
                {
                    pending.Push(subtree.Subtree!.Value);
                }
            }
        }

        Assert.All(nodes, node => Assert.NotNull(node.SecurityDescriptor));
        Assert.All(nodes, node => Assert.Null(node.UnknownProperties));
        var stream = Assert.Single(nodes.Where(node => node.Streams is not null).SelectMany(node => node.Streams!).DistinctBy(stream => (stream.Name, stream.Content.Single())));
        Assert.Equal(MetadataFormatFixture.StreamName, stream.Name);
        Assert.Equal(MetadataFormatFixture.StreamText, System.Text.Encoding.UTF8.GetString(await reader.ReadAsync(stream.Content.Single(), BlobType.Data, Ct)));
    }

    [Fact]
    public async Task Forget_and_prune_keep_the_descriptors_and_streams_that_the_kept_snapshot_uses()
    {
        using var temp = new TempDirectory();
        var repository = await MetadataFormatFixture.OpenCopyAsync(temp, Ct);
        var recorder = MetadataFormatFixture.Descriptors(2);
        repository.FileSystem = recorder;
        await repository.ForgetAsync(new ForgetRequest(new RetentionPolicy { KeepLast = 1, KeepHourly = 0, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0, KeepYearly = 0 }), Ct);

        var prune = await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
        var verify = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);
        await repository.RestoreAsync(new RestoreRequest(SecondSnapshot, temp.Combine("restored")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(RunOutcome.Succeeded, prune.Outcome);
        Assert.True(prune.Summary.BlobsUnused > 0, "The first snapshot's own blobs should be pruned.");
        Assert.True(verify.IsIntact, string.Join(Environment.NewLine, verify.Problems));
        Assert.Equal(5, recorder.Written.Count);
        Assert.Equal(MetadataFormatFixture.PrivateSddl[1], Sddl(recorder.Written[temp.Combine("restored", "Documents", "private.txt")]));
    }

    private static string Sddl(byte[] descriptor) =>
        new System.Security.AccessControl.RawSecurityDescriptor(descriptor, 0).GetSddlForm(System.Security.AccessControl.AccessControlSections.All);

    /// <summary>
    /// Writes the fixture when <c>SHADOW_BACKUP_WRITE_METADATA_FIXTURE</c> names an empty folder; skipped otherwise. Only
    /// for a deliberate new format version.
    /// </summary>
    [Fact]
    public async Task Generate_fixture()
    {
        var output = Environment.GetEnvironmentVariable(MetadataFormatFixture.WriteVariable);
        Assert.SkipWhen(string.IsNullOrEmpty(output), $"Set {MetadataFormatFixture.WriteVariable} to an empty folder to write a new fixture.");
        using var temp = new TempDirectory();
        Directory.CreateDirectory(output!);

        await MetadataFormatFixture.GenerateAsync(output!, temp, Ct);
    }
}
