using System.Text.Json;
using System.Text.Json.Nodes;

using ShadowBackup.Compression;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Pipelines;
using ShadowBackup.Runs;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>
/// docs/format.md §15: a later v1 writer may add optional descriptive properties to tree nodes. This reader must never
/// drop such metadata silently, and must never crash on a node type it does not know. The snapshots here are synthetic: a
/// real backup whose trees are rewritten with extra JSON.
/// </summary>
/// <remarks>
/// The extra properties <c>futureDescriptor</c> (a Blob ID) and <c>futureStreams</c> (a list of <c>{ name, content }</c>)
/// have the shapes of M2's <c>securityDescriptor</c> and <c>streams</c> under names this build does not know: this is
/// exactly how an M1 reader sees a snapshot that M2 wrote (contents restored, one warning per entry, blobs kept by prune).
/// </remarks>
public sealed class ForwardCompatibilityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Restoring_an_entry_with_unknown_properties_warns_once_per_entry_naming_them_and_still_restores_it()
    {
        using var temp = new TempDirectory();
        var (repository, source, snapshotId) = await BackUpAsync(temp);
        var rewritten = await RewriteAsync(repository, snapshotId, (path, node) =>
        {
            if (path == @"Documents\notes.txt")
            {
                node["futureDescriptor"] = new string('a', 64);
                node["futureStreams"] = new JsonArray(new JsonObject { ["name"] = "Zone.Identifier", ["content"] = new JsonArray() });
            }
        });

        var result = await repository.RestoreAsync(new RestoreRequest(rewritten, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, result.Outcome);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(@"Documents\notes.txt", warning.Path);
        Assert.Contains("futureDescriptor", warning.Message, StringComparison.Ordinal);
        Assert.Contains("futureStreams", warning.Message, StringComparison.Ordinal);
        TestData.AssertSameTree(source, temp.Combine("restored", "Documents"));
        TestData.AssertSameMetadata(source, temp.Combine("restored", "Documents"));
    }

    [Fact]
    public async Task Every_restored_folder_and_file_with_unknown_properties_gets_its_own_warning()
    {
        using var temp = new TempDirectory();
        var (repository, source, snapshotId) = await BackUpAsync(temp);
        var rewritten = await RewriteAsync(repository, snapshotId, (_, node) => node["futureDescriptor"] = new string('b', 64));

        var result = await repository.RestoreAsync(new RestoreRequest(rewritten, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, result.Outcome);
        Assert.Equal(
            ["Documents", @"Documents\notes.txt", @"Documents\sub", @"Documents\sub\data.bin"],
            result.Warnings.Select(warning => warning.Path).Order(StringComparer.Ordinal));
        Assert.All(result.Warnings, warning => Assert.Contains("futureDescriptor", warning.Message, StringComparison.Ordinal));
        TestData.AssertSameTree(source, temp.Combine("restored", "Documents"));
        TestData.AssertSameMetadata(source, temp.Combine("restored", "Documents"));
    }

    [Fact]
    public async Task A_snapshot_with_unknown_properties_lists_verifies_and_is_forgotten_and_pruned_like_any_other()
    {
        using var temp = new TempDirectory();
        var (repository, _, snapshotId) = await BackUpAsync(temp);
        var rewritten = await RewriteAsync(repository, snapshotId, (_, node) => node["futureStreams"] = new JsonArray());

        var snapshots = await repository.ListSnapshotsAsync(cancellationToken: Ct);
        var listing = await repository.ListTreeAsync(new TreeListRequest(rewritten) { Recursive = true }, Ct);
        var verify = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);
        var forget = await repository.ForgetAsync(new ForgetRequest(new RetentionPolicy { KeepLast = 1, KeepHourly = 0, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0, KeepYearly = 0 }), Ct);
        var prune = await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);
        var afterPrune = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);
        var restored = await repository.RestoreAsync(new RestoreRequest(rewritten, temp.Combine("restored")), Ct);

        Assert.Contains(snapshots, snapshot => snapshot.Id == rewritten);
        Assert.Equal(
            ["Documents", @"Documents\notes.txt", @"Documents\sub", @"Documents\sub\data.bin"],
            listing.Entries.Select(entry => entry.Path).Order(StringComparer.Ordinal));
        Assert.True(verify.IsIntact, string.Join(Environment.NewLine, verify.Problems));
        Assert.Equal(RunOutcome.Succeeded, forget.Outcome);
        Assert.Equal([rewritten], (await repository.ListSnapshotsAsync(cancellationToken: Ct)).Select(snapshot => snapshot.Id));
        Assert.Equal(RunOutcome.Succeeded, prune.Outcome);
        Assert.True(afterPrune.IsIntact, string.Join(Environment.NewLine, afterPrune.Problems));
        Assert.Equal(RunOutcome.CompletedWithWarnings, restored.Outcome);
        Assert.Equal(4, restored.Warnings.Count);
    }

    [Fact]
    public async Task Prune_keeps_trees_with_unknown_properties_byte_for_byte()
    {
        using var temp = new TempDirectory();
        var (repository, _, snapshotId) = await BackUpAsync(temp);
        // Two generations, so the pack written first holds a still-used tree next to unused ones and gets repacked.
        var first = await RewriteAsync(repository, snapshotId, (_, node) => node["futureDescriptor"] = new string('c', 64));
        var rewritten = await RewriteAsync(repository, first, (path, node) =>
        {
            if (path == @"Documents\notes.txt")
            {
                node["futureDescriptor"] = new string('e', 64);
            }
        });
        var before = await TreeBlobsAsync(repository, rewritten);
        await repository.ForgetAsync(new ForgetRequest(new RetentionPolicy { KeepLast = 1, KeepHourly = 0, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0, KeepYearly = 0 }), Ct);

        var prune = await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);

        Assert.Equal(RunOutcome.Succeeded, prune.Outcome);
        Assert.True(prune.Summary.PacksRepacked > 0, "The test needs prune to repack a tree with unknown properties.");
        Assert.Equal(before, await TreeBlobsAsync(repository, rewritten));
        var verify = await repository.VerifyAsync(new VerifyRequest { ReadData = true }, Ct);
        Assert.True(verify.IsIntact, string.Join(Environment.NewLine, verify.Problems));
    }

    [Fact]
    public async Task Prune_keeps_blobs_that_only_unknown_properties_reference()
    {
        // M2's securityDescriptor and streams[].content hold Blob IDs: an older prune must not delete what they use.
        using var temp = new TempDirectory();
        var (repository, _, snapshotId) = await BackUpAsync(temp);
        var extra = temp.Combine("Extra");
        Directory.CreateDirectory(extra);
        await File.WriteAllTextAsync(Path.Combine(extra, "descriptor.bin"), "a security descriptor", Ct);
        await File.WriteAllTextAsync(Path.Combine(extra, "stream.bin"), "an alternate data stream", Ct);
        var extraSnapshot = (await repository.BackupAsync(new BackupRequest([extra]), Ct)).SnapshotId!;
        var contents = await ContentsAsync(repository, extraSnapshot);
        var descriptor = contents["descriptor.bin"].Single();
        var stream = contents["stream.bin"].Single();
        var rewritten = await RewriteAsync(repository, snapshotId, (path, node) =>
        {
            if (path == @"Documents\notes.txt")
            {
                node["futureDescriptor"] = descriptor;
                node["futureStreams"] = new JsonArray(new JsonObject { ["name"] = "Zone.Identifier", ["content"] = new JsonArray(stream) });
            }
        });
        await repository.Backend.DeleteAsync(RepositoryLayout.SnapshotName(snapshotId), Ct);
        await repository.Backend.DeleteAsync(RepositoryLayout.SnapshotName(extraSnapshot), Ct);

        var prune = await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct);

        Assert.Equal(RunOutcome.Succeeded, prune.Outcome);
        Assert.True(prune.Summary.BlobsUnused > 0, "The extra snapshot's trees should be pruned.");
        using var compressor = new ZstdCompressor(3);
        var reader = new BlobReader(repository.Backend, repository.Keys, compressor, await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct));
        Assert.Equal("a security descriptor", System.Text.Encoding.UTF8.GetString(await reader.ReadAsync(BlobId.Parse(descriptor), BlobType.Data, Ct)));
        Assert.Equal("an alternate data stream", System.Text.Encoding.UTF8.GetString(await reader.ReadAsync(BlobId.Parse(stream), BlobType.Data, Ct)));
        Assert.Equal(RunOutcome.CompletedWithWarnings, (await repository.RestoreAsync(new RestoreRequest(rewritten, temp.Combine("restored")), Ct)).Outcome);
    }

    [Fact]
    public async Task A_backup_whose_parent_has_unknown_properties_records_only_what_this_version_captures()
    {
        using var temp = new TempDirectory();
        var (repository, source, snapshotId) = await BackUpAsync(temp);
        var parent = await RewriteAsync(repository, snapshotId, (_, node) => node["futureDescriptor"] = new string('d', 64));

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(parent, (await new SnapshotStore(repository.Backend, repository.Keys).ReadAsync(backup.SnapshotId!, Ct)).Parent);
        Assert.Equal(0, backup.Summary.BytesRead); // the parent's unchanged files were reused...
        Assert.Equal(await TreeBlobsAsync(repository, snapshotId), await TreeBlobsAsync(repository, backup.SnapshotId!)); // ...but not its unknown properties
        var restored = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")), Ct);
        Assert.Equal(RunOutcome.Succeeded, restored.Outcome);
    }

    [Fact]
    public async Task An_entry_of_an_unknown_type_fails_the_restore_naming_its_path_and_the_rest_is_restored()
    {
        using var temp = new TempDirectory();
        var (repository, _, snapshotId) = await BackUpAsync(temp);
        var rewritten = await RewriteAsync(repository, snapshotId, WithFutureType);

        var result = await repository.RestoreAsync(new RestoreRequest(rewritten, temp.Combine("restored")), Ct);

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(@"Documents\sub\data.bin", warning.Path);
        Assert.Contains("'stream-set'", warning.Message, StringComparison.Ordinal);
        Assert.Equal(1, result.Summary.FilesFailed);
        Assert.Equal("hello", await File.ReadAllTextAsync(temp.Combine("restored", "Documents", "notes.txt"), Ct));
        Assert.False(Path.Exists(temp.Combine("restored", "Documents", "sub", "data.bin")));
        Assert.True(Directory.Exists(temp.Combine("restored", "Documents", "sub")));
    }

    [Fact]
    public async Task Listing_or_verifying_an_entry_of_an_unknown_type_names_its_path()
    {
        using var temp = new TempDirectory();
        var (repository, _, snapshotId) = await BackUpAsync(temp);
        var rewritten = await RewriteAsync(repository, snapshotId, WithFutureType);

        var list = await Assert.ThrowsAsync<RepositoryException>(
            () => repository.ListTreeAsync(new TreeListRequest(rewritten) { Recursive = true }, Ct));
        var verify = await repository.VerifyAsync(new VerifyRequest(), Ct);

        Assert.Equal(RepositoryError.UnsupportedFormat, list.Error);
        Assert.Contains(@"Documents\sub\data.bin", list.Message, StringComparison.Ordinal);
        Assert.Contains("'stream-set'", list.Message, StringComparison.Ordinal);
        var problem = Assert.Single(verify.Problems);
        Assert.Contains("'stream-set'", problem.Message, StringComparison.Ordinal);
        Assert.Equal([new VerifyAffected(rewritten, @"Documents\sub\data.bin")], problem.Affected);
    }

    [Fact]
    public async Task Prune_refuses_to_run_when_a_snapshot_holds_an_entry_of_an_unknown_type()
    {
        using var temp = new TempDirectory();
        var (repository, _, snapshotId) = await BackUpAsync(temp);
        await RewriteAsync(repository, snapshotId, WithFutureType);
        await repository.ForgetAsync(new ForgetRequest(new RetentionPolicy { KeepLast = 1, KeepHourly = 0, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0, KeepYearly = 0 }), Ct);
        var packs = await repository.Backend.ListAsync("data/", Ct).ToListAsync(Ct);

        var prune = await Assert.ThrowsAsync<RepositoryException>(() => repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, Ct));

        Assert.Equal(RepositoryError.UnsupportedFormat, prune.Error);
        Assert.Contains("data.bin", prune.Message, StringComparison.Ordinal);
        Assert.Contains("'stream-set'", prune.Message, StringComparison.Ordinal);
        Assert.Equal(packs, await repository.Backend.ListAsync("data/", Ct).ToListAsync(Ct));
    }

    [Fact]
    public async Task A_backup_whose_parent_has_an_entry_of_an_unknown_type_reads_that_file_again()
    {
        using var temp = new TempDirectory();
        var (repository, source, snapshotId) = await BackUpAsync(temp);
        await RewriteAsync(repository, snapshotId, WithFutureType);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(10_000, backup.Summary.BytesRead);
        Assert.Equal(await TreeBlobsAsync(repository, snapshotId), await TreeBlobsAsync(repository, backup.SnapshotId!));
    }

    /// <summary>Turns <c>Documents\sub\data.bin</c> into a node of a type this version does not know.</summary>
    private static void WithFutureType(string path, JsonObject node)
    {
        if (path == @"Documents\sub\data.bin")
        {
            node["type"] = "stream-set";
        }
    }

    /// <summary>Every tree blob of a snapshot, depth first: its ID and its stored plaintext.</summary>
    private static async Task<List<(string Id, string Json)>> TreeBlobsAsync(Repository repository, string snapshotId)
    {
        var snapshot = await new SnapshotStore(repository.Backend, repository.Keys).ReadAsync(snapshotId, Ct);
        using var compressor = new ZstdCompressor(3);
        var index = await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct);
        var reader = new BlobReader(repository.Backend, repository.Keys, compressor, index);
        var trees = new List<(string, string)>();
        var pending = new Stack<BlobId>([snapshot.Tree]);
        while (pending.TryPop(out var id))
        {
            var plaintext = await reader.ReadAsync(id, BlobType.Tree, Ct);
            trees.Add((id.ToString(), System.Text.Encoding.UTF8.GetString(plaintext)));
            foreach (var node in JsonNode.Parse(plaintext)!["nodes"]!.AsArray())
            {
                if ((string?)node!["subtree"] is { } subtree)
                {
                    pending.Push(BlobId.Parse(subtree));
                }
            }
        }

        return trees;
    }

    /// <summary>The content Blob IDs of every file in a snapshot, by file name.</summary>
    private static async Task<Dictionary<string, List<string>>> ContentsAsync(Repository repository, string snapshotId)
    {
        var contents = new Dictionary<string, List<string>>();
        foreach (var (_, json) in await TreeBlobsAsync(repository, snapshotId))
        {
            foreach (var node in JsonNode.Parse(json)!["nodes"]!.AsArray())
            {
                if (node!["content"] is JsonArray content)
                {
                    contents.Add((string)node["name"]!, [.. content.Select(id => (string)id!)]);
                }
            }
        }

        return contents;
    }

    /// <summary>A two-file source with a subfolder, backed up once.</summary>
    private static async Task<(Repository Repository, string Source, string SnapshotId)> BackUpAsync(TempDirectory temp)
    {
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        await File.WriteAllTextAsync(Path.Combine(source, "notes.txt"), "hello", Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "sub", "data.bin"), TestData.Random(10_000, seed: 1), Ct);
        var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", Ct);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);
        return (repository, source, backup.SnapshotId!);
    }

    /// <summary>
    /// Writes a copy of a snapshot whose tree nodes went through <paramref name="edit"/> (path inside the snapshot, node JSON),
    /// as a later writer would have written them. Returns the new snapshot's ID.
    /// </summary>
    private static async Task<string> RewriteAsync(Repository repository, string snapshotId, Action<string, JsonObject> edit)
    {
        var store = new SnapshotStore(repository.Backend, repository.Keys);
        var snapshot = await store.ReadAsync(snapshotId, Ct);
        using var compressor = new ZstdCompressor(3);
        var index = await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct);
        var reader = new BlobReader(repository.Backend, repository.Keys, compressor, index);
        using var scope = new PipelineScope(Ct);
        await using var writer = BlobWriter.Start(
            repository.Backend, repository.Keys, () => new ZstdCompressor(3), index, repository.Config.PackTargetSize, scope, BackupPipelineOptions.Default);

        async Task<BlobId> RewriteTreeAsync(BlobId id, string prefix)
        {
            var tree = JsonNode.Parse(await reader.ReadAsync(id, BlobType.Tree, Ct))!.AsObject();
            foreach (var node in tree["nodes"]!.AsArray().Select(node => node!.AsObject()))
            {
                var path = prefix + (string)node["name"]!;
                if ((string?)node["subtree"] is { } subtree)
                {
                    node["subtree"] = (await RewriteTreeAsync(BlobId.Parse(subtree), path + "\\")).ToString();
                }

                edit(path, node);
            }

            return await await writer.AddAsync(BlobType.Tree, JsonSerializer.SerializeToUtf8Bytes(tree));
        }

        var root = await RewriteTreeAsync(snapshot.Tree, string.Empty);
        await writer.CompleteAsync();
        return await store.WriteAsync(snapshot with { Tree = root, Time = snapshot.Time.AddSeconds(1) }, Ct);
    }
}
