namespace Vss.Net.Tests;

/// <summary>
/// The <see cref="VssRequester"/> public API against the real VSS service. Taking a shadow copy needs an elevated
/// process, so those tests skip dynamically when the process is not elevated; they run in the elevated CI leg.
/// </summary>
public sealed class SnapshotSetTests : IDisposable
{
    private static readonly byte[] Content = "held open with no sharing"u8.ToArray();

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private VssRequester NewRequester() => new(new VssRequesterOptions { StateDirectory = _temp.Combine("state") });

    private string WriteSourceFile()
    {
        var source = _temp.Combine("source");
        Directory.CreateDirectory(source);
        var file = Path.Combine(source, "locked.bin");
        File.WriteAllBytes(file, Content);
        return file;
    }

    [Fact]
    public async Task A_file_held_open_with_no_sharing_reads_through_the_snapshot()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var file = WriteSourceFile();
        using var locked = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => File.ReadAllBytes(file));

        await using var set = await NewRequester().CreateSnapshotSetAsync([file], TestContext.Current.CancellationToken);

        Assert.Equal(Content, File.ReadAllBytes(set.MapPath(file)));
    }

    [Fact]
    public async Task A_path_maps_into_the_snapshot_of_its_volume()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var file = WriteSourceFile();
        var volumeRoot = Path.GetPathRoot(file)!;

        await using var set = await NewRequester().CreateSnapshotSetAsync([volumeRoot], TestContext.Current.CancellationToken);

        var snapshot = Assert.Single(set.Snapshots);
        Assert.NotEqual(Guid.Empty, set.Id);
        Assert.StartsWith(@"\\?\Volume{", snapshot.VolumeName, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(@"\\?\GLOBALROOT\Device\", snapshot.DeviceObject, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(snapshot.DeviceObject + @"\" + file[volumeRoot.Length..], set.MapPath(file), ignoreCase: true);
        Assert.True(set.TryMapPath(file, out var mapped));
        Assert.Equal(set.MapPath(file), mapped);
    }

    [Fact]
    public async Task Several_paths_on_one_volume_share_one_snapshot()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var file = WriteSourceFile();

        await using var set = await NewRequester().CreateSnapshotSetAsync(
            [file, Path.GetDirectoryName(file)!, Path.GetPathRoot(file)!], TestContext.Current.CancellationToken);

        Assert.Single(set.Snapshots);
    }

    [Fact]
    public async Task Sets_requested_at_the_same_time_are_all_taken_one_after_another()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var file = WriteSourceFile();
        var requesters = Enumerable.Range(0, 3).Select(_ => NewRequester()).ToList();

        var sets = await Task.WhenAll(requesters.Select(requester =>
            requester.CreateSnapshotSetAsync([file], TestContext.Current.CancellationToken)));

        try
        {
            Assert.All(sets, set => Assert.Equal(Content, File.ReadAllBytes(set.MapPath(file))));
        }
        finally
        {
            foreach (var set in sets)
            {
                await set.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task The_snapshot_is_gone_after_dispose()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var file = WriteSourceFile();
        var requester = NewRequester();
        var set = await requester.CreateSnapshotSetAsync([file], TestContext.Current.CancellationToken);
        var mapped = set.MapPath(file);
        Assert.True(File.Exists(mapped));

        await set.DisposeAsync();

        Assert.False(File.Exists(mapped));
        Assert.Throws<ObjectDisposedException>(() => set.MapPath(file));
        Assert.Empty(await NewRequester().GetOrphanedSetsAsync(TestContext.Current.CancellationToken));
        set.Dispose(); // Idempotent.
    }

    [Fact]
    public async Task Sets_left_behind_by_an_earlier_requester_are_listed_and_deleted_as_orphans()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var file = WriteSourceFile();
        // The first requester stands for an earlier run of the program that never deleted its set.
        await using var abandoned = await NewRequester().CreateSnapshotSetAsync([file], TestContext.Current.CancellationToken);
        var mapped = abandoned.MapPath(file);
        var current = NewRequester();
        await using var own = await current.CreateSnapshotSetAsync([file], TestContext.Current.CancellationToken);

        var orphan = Assert.Single(await current.GetOrphanedSetsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(abandoned.Id, orphan.Id);
        Assert.Contains(abandoned.Snapshots[0].VolumeName, orphan.VolumeNames, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(1, await current.DeleteOrphanedSetsAsync(TestContext.Current.CancellationToken));

        Assert.False(File.Exists(mapped));
        Assert.True(File.Exists(own.MapPath(file)));
        Assert.Empty(await current.GetOrphanedSetsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Sets_from_another_requester_name_are_never_orphans()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var file = WriteSourceFile();
        var other = new VssRequester(new VssRequesterOptions { Name = "Other", StateDirectory = _temp.Combine("state") });
        await using var set = await other.CreateSnapshotSetAsync([file], TestContext.Current.CancellationToken);

        Assert.Empty(await NewRequester().GetOrphanedSetsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cancelling_creation_leaves_no_snapshot_behind()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        var file = WriteSourceFile();

        // Cancel at several points of the requester flow; each attempt either completes or cancels cleanly.
        for (var delay = 0; delay <= 400; delay += 100)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            cts.CancelAfter(delay);
            try
            {
                await using var set = await NewRequester().CreateSnapshotSetAsync([file], cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Expected for most delays.
            }

            Assert.Empty(await NewRequester().GetOrphanedSetsAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task A_standard_user_gets_a_typed_access_denied_error()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        var file = WriteSourceFile();

        var error = await Assert.ThrowsAsync<VssAccessDeniedException>(
            () => NewRequester().CreateSnapshotSetAsync([file], TestContext.Current.CancellationToken));

        Assert.IsAssignableFrom<VssException>(error);
        Assert.Equal(unchecked((int)0x80070005), error.HResult);
        Assert.Equal("E_ACCESSDENIED", error.ErrorName);
        Assert.Contains("administrator", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(error.FailedWriters);
        // Nothing was started, so nothing is recorded as a possible orphan.
        Assert.Empty(await NewRequester().GetOrphanedSetsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_set_needs_at_least_one_path()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => NewRequester().CreateSnapshotSetAsync([], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_relative_path_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => NewRequester().CreateSnapshotSetAsync([@"relative\path"], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_already_cancelled_token_cancels_before_any_VSS_work()
    {
        var file = WriteSourceFile();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => NewRequester().CreateSnapshotSetAsync([file], new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task No_recorded_sets_means_no_orphans()
    {
        Assert.Empty(await NewRequester().GetOrphanedSetsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await NewRequester().DeleteOrphanedSetsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_requester_name_must_be_usable_as_a_folder_name()
    {
        Assert.Throws<ArgumentException>(() => new VssRequester(new VssRequesterOptions { Name = @"a\b" }));
        Assert.Throws<ArgumentException>(() => new VssRequester(new VssRequesterOptions { Name = " " }));
    }
}
