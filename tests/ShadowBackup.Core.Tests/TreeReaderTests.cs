using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>
/// The tree reader the service's index cache is filled from: a snapshot's trees by their IDs, each entry with its
/// subtree ID and a fingerprint of its content (its chunk list), so caches can share trees and compare versions.
/// </summary>
public sealed class TreeReaderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reading_a_snapshot_from_its_root_tree_yields_what_listing_it_yields()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "sub", "b.txt"), "beta", Ct);
        using var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        var snapshot = (await repository.ListSnapshotsAsync(cancellationToken: Ct)).Single();

        using var reader = await repository.OpenTreeReaderAsync(Ct);
        var walked = new List<TreeEntry>();
        await WalkAsync(reader, snapshot.Tree, "", walked);

        var listed = await repository.ListTreeAsync(new TreeListRequest(snapshot.Id) { Recursive = true }, Ct);
        Assert.Equal(listed.Entries, walked);
    }

    [Fact]
    public async Task Unchanged_folders_keep_their_tree_ID_and_unchanged_files_their_fingerprint()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "same"));
        await File.WriteAllTextAsync(Path.Combine(source, "same", "s.txt"), "stays", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "alpha", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "b.txt"), "beta", Ct);
        using var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "ALPHA, changed", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        var snapshots = await repository.ListSnapshotsAsync(cancellationToken: Ct);

        using var reader = await repository.OpenTreeReaderAsync(Ct);
        var before = await DocumentsAsync(reader, snapshots[0].Tree);
        var after = await DocumentsAsync(reader, snapshots[1].Tree);

        Assert.NotEqual(before["a.txt"].ContentFingerprint, after["a.txt"].ContentFingerprint);
        Assert.Equal(before["b.txt"].ContentFingerprint, after["b.txt"].ContentFingerprint);
        Assert.NotNull(after["b.txt"].ContentFingerprint);
        Assert.Equal(before["same"].Subtree, after["same"].Subtree);
        Assert.NotNull(after["same"].Subtree);
        Assert.Null(after["same"].ContentFingerprint);
    }

    private static async Task<Dictionary<string, TreeItem>> DocumentsAsync(TreeReader reader, string root)
    {
        var top = await reader.ReadTreeAsync(root, Ct);
        var documents = await reader.ReadTreeAsync(top.Single().Subtree!, Ct);
        return documents.ToDictionary(item => item.Name);
    }

    private static async Task WalkAsync(TreeReader reader, string treeId, string prefix, List<TreeEntry> entries)
    {
        foreach (var item in await reader.ReadTreeAsync(treeId, Ct))
        {
            entries.Add(new TreeEntry(prefix + item.Name, item.Type, item.Size, item.Mtime) { LinkTarget = item.LinkTarget });
            if (item.Subtree is { } subtree)
            {
                await WalkAsync(reader, subtree, prefix + item.Name + "\\", entries);
            }
        }
    }
}
