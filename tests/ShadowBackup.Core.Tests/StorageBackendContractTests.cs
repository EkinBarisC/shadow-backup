using ShadowBackup.Storage;
using ShadowBackup.Windows;

namespace ShadowBackup.Tests;

/// <summary>
/// The <see cref="IStorageBackend"/> contract every backend must meet (docs/format.md §1, §2). The SMB backend runs it on
/// a loopback share (<see cref="LoopbackShare"/>), and is skipped where there is none.
/// </summary>
public sealed class StorageBackendContractTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly List<IDisposable> _connections = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Backends => ["memory", "local", "smb"];

    public void Dispose()
    {
        foreach (var connection in _connections)
        {
            connection.Dispose();
        }

        _temp.Dispose();
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Put_if_absent_stores_once_accepts_identical_content_and_rejects_different_content(string kind)
    {
        var backend = Create(kind);

        Assert.True(await backend.PutIfAbsentAsync("data/ab/abc", "one"u8.ToArray(), Ct));
        Assert.False(await backend.PutIfAbsentAsync("data/ab/abc", "one"u8.ToArray(), Ct));
        await Assert.ThrowsAsync<StorageConflictException>(() => backend.PutIfAbsentAsync("data/ab/abc", "two"u8.ToArray(), Ct));

        Assert.Equal("one"u8.ToArray(), await backend.GetAsync("data/ab/abc", Ct));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Range_get_returns_the_requested_slice_and_rejects_ranges_outside_the_object(string kind)
    {
        var backend = Create(kind);
        await backend.PutIfAbsentAsync("pack", "0123456789"u8.ToArray(), Ct);

        Assert.Equal("3456"u8.ToArray(), await backend.GetRangeAsync("pack", 3, 4, Ct));
        Assert.Empty(await backend.GetRangeAsync("pack", 10, 0, Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => backend.GetRangeAsync("pack", 8, 3, Ct));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task An_object_another_reader_is_reading_can_be_deleted(string kind)
    {
        // Prune deletes index files and packs while the service may be reading them (the index cache, a restore): the
        // delete must not fail because a reader has the object open.
        var backend = Create(kind);
        var names = Enumerable.Range(0, 100).Select(i => $"index/{i:x4}").ToList();
        foreach (var name in names)
        {
            await backend.PutIfAbsentAsync(name, TestData.Random(256 * 1024, names.IndexOf(name)), Ct);
        }

        using var stopReading = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stopReading.IsCancellationRequested)
            {
                foreach (var name in names)
                {
                    try
                    {
                        await backend.GetAsync(name, Ct);
                    }
                    catch (StorageObjectNotFoundException)
                    {
                        // Deleted meanwhile.
                    }
                }
            }
        })).ToList();

        try
        {
            foreach (var name in names)
            {
                await backend.DeleteAsync(name, Ct);
            }
        }
        finally
        {
            await stopReading.CancelAsync();
            await Task.WhenAll(readers);
        }

        Assert.Empty(await backend.ListAsync("index/", Ct).ToListAsync(Ct));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Reading_a_missing_object_throws_not_found(string kind)
    {
        var backend = Create(kind);

        await Assert.ThrowsAsync<StorageObjectNotFoundException>(() => backend.GetAsync("snapshots/missing", Ct));
        await Assert.ThrowsAsync<StorageObjectNotFoundException>(() => backend.GetRangeAsync("snapshots/missing", 0, 1, Ct));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task List_returns_names_under_a_prefix_in_ordinal_order(string kind)
    {
        var backend = Create(kind);
        foreach (var name in new[] { "index/b", "data/ff/ff1", "index/a", "data/0a/0a1", "config" })
        {
            await backend.PutIfAbsentAsync(name, new byte[] { 1 }, Ct);
        }

        Assert.Equal(["data/0a/0a1", "data/ff/ff1"], await backend.ListAsync("data/", Ct).ToListAsync(Ct));
        Assert.Equal(["config", "data/0a/0a1", "data/ff/ff1", "index/a", "index/b"], await backend.ListAsync("", Ct).ToListAsync(Ct));
        Assert.Empty(await backend.ListAsync("locks/", Ct).ToListAsync(Ct));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Delete_removes_an_object_and_deleting_a_missing_one_is_not_an_error(string kind)
    {
        var backend = Create(kind);
        await backend.PutIfAbsentAsync("locks/x", new byte[] { 1 }, Ct);

        await backend.DeleteAsync("locks/x", Ct);
        await backend.DeleteAsync("locks/x", Ct);

        Assert.Empty(await backend.ListAsync("locks/", Ct).ToListAsync(Ct));
        Assert.True(await backend.PutIfAbsentAsync("locks/x", new byte[] { 2 }, Ct));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Names_that_could_escape_the_repository_are_rejected(string kind)
    {
        var backend = Create(kind);

        foreach (var name in new[] { "../outside", "data/../../x", "C:/x", "data\\x", "/abs", "a//b" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => backend.PutIfAbsentAsync(name, new byte[] { 1 }, Ct));
        }
    }

    [Fact]
    public async Task The_local_backend_persists_objects_as_files_and_leaves_no_temporary_files()
    {
        var backend = new LocalFileSystemBackend(_temp.Path);

        await backend.PutIfAbsentAsync("data/ab/abc", "content"u8.ToArray(), Ct);

        Assert.Equal([_temp.Combine("data", "ab", "abc")], Directory.GetFiles(_temp.Path, "*", SearchOption.AllDirectories));
        Assert.Equal("content"u8.ToArray(), await new LocalFileSystemBackend(_temp.Path).GetAsync("data/ab/abc", Ct));
    }

    [Fact]
    public async Task The_local_backend_deletes_a_read_only_object_without_leaving_a_temporary_file()
    {
        var backend = new LocalFileSystemBackend(_temp.Path);
        await backend.PutIfAbsentAsync("data/ab/abc", "content"u8.ToArray(), Ct);
        File.SetAttributes(_temp.Combine("data", "ab", "abc"), FileAttributes.ReadOnly);

        await backend.DeleteAsync("data/ab/abc", Ct);

        Assert.Empty(Directory.GetFiles(_temp.Path, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Listing_the_local_backend_removes_what_an_interrupted_delete_or_write_left_behind()
    {
        var backend = new LocalFileSystemBackend(_temp.Path);
        await backend.PutIfAbsentAsync("data/ab/abc", "content"u8.ToArray(), Ct);
        // A delete renamed its object away but could not delete it (something held it); a crashed write left its
        // temporary file a day ago; a write running now has its temporary file open.
        var deleted = _temp.Combine("data", "ab", $"abd.{Guid.NewGuid():N}.sb-deleted");
        var crashed = _temp.Combine("data", "ab", $"abe.{Guid.NewGuid():N}.sb-tmp");
        var writing = _temp.Combine("data", "ab", $"abf.{Guid.NewGuid():N}.sb-tmp");
        File.WriteAllText(deleted, "old");
        File.WriteAllText(crashed, "half");
        File.SetLastWriteTimeUtc(crashed, DateTime.UtcNow.AddDays(-2));
        File.WriteAllText(writing, "half");

        Assert.Equal(["data/ab/abc"], await backend.ListAsync("", Ct).ToListAsync(Ct));

        Assert.Equal(
            [_temp.Combine("data", "ab", "abc"), writing],
            Directory.GetFiles(_temp.Path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_smb_backend_persists_objects_as_files_on_the_share_and_leaves_no_temporary_files()
    {
        var backend = (SmbStorageBackend)Create("smb");

        await backend.PutIfAbsentAsync("data/ab/abc", "content"u8.ToArray(), Ct);

        Assert.Equal([_temp.Combine("repo", "data", "ab", "abc")], Directory.GetFiles(_temp.Path, "*", SearchOption.AllDirectories));
        Assert.Equal("content"u8.ToArray(), await new LocalFileSystemBackend(_temp.Combine("repo")).GetAsync("data/ab/abc", Ct));
    }

    private IStorageBackend Create(string kind)
    {
        switch (kind)
        {
            case "memory":
                return new InMemoryStorageBackend();
            case "local":
                return new LocalFileSystemBackend(_temp.Combine("repo"));
            case "smb":
                var unc = LoopbackShare.UncPathOf(_temp.Combine("repo"));
                Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);
                var backend = SmbStorageBackend.Connect(unc!);
                _connections.Add(backend);
                return backend;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }
}
