using System.Security.Principal;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The destination check: whether a destination can be reached, or the plain reason why not, with nothing registered or
/// created; and what it holds (nothing, a repository with its details, or other files) and its space.
/// </summary>
public sealed class DestinationCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_local_folder_is_reachable_and_nothing_is_registered()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();

        var reply = await service.RepositoriesClient().CheckDestinationAsync(
            new CheckDestinationRequest { Path = destination.Path }, cancellationToken: Ct);

        Assert.True(reply.Reachable);
        Assert.Empty(reply.Code);
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
    }

    [Fact]
    public async Task A_missing_folder_whose_parent_exists_is_reachable_and_is_not_created()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");

        var reply = await service.RepositoriesClient().CheckDestinationAsync(new CheckDestinationRequest { Path = path }, cancellationToken: Ct);

        Assert.True(reply.Reachable);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public async Task A_folder_under_a_missing_parent_is_not_found_and_nothing_is_created()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var parent = destination.Combine("missing");
        var path = Path.Combine(parent, "repo");

        var reply = await service.RepositoriesClient().CheckDestinationAsync(new CheckDestinationRequest { Path = path }, cancellationToken: Ct);

        Assert.False(reply.Reachable);
        Assert.Equal(ServiceMessageCodes.DestinationMissing, reply.Code);
        Assert.Equal([path], reply.Args);
        Assert.Contains(path, reply.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(parent));
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
    }

    [Fact]
    public async Task A_folder_the_caller_may_not_list_is_access_denied()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("denied");
        Directory.CreateDirectory(path);
        using var deny = Acl.Deny(path, WindowsIdentity.GetCurrent().User!);

        var reply = await service.RepositoriesClient().CheckDestinationAsync(new CheckDestinationRequest { Path = path }, cancellationToken: Ct);

        Assert.False(reply.Reachable);
        Assert.Equal(ServiceMessageCodes.DestinationAccessDenied, reply.Code);
        Assert.Equal([path], reply.Args);
    }

    [Fact]
    public async Task A_share_that_refuses_the_given_credential_is_reported_as_wrong_credentials_and_nothing_is_registered()
    {
        using var destination = new TempDirectory();
        var unc = LoopbackShare.UncPathOf(destination.Combine("repo"));
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);
        await using var service = await ServiceTestHost.StartAsync();

        var reply = await service.RepositoriesClient().CheckDestinationAsync(
            new CheckDestinationRequest
            {
                Path = unc,
                ShareCredential = new ShareCredential { UserName = $"no-such-user-{Guid.NewGuid():N}"[..20], Password = "wrong" },
            },
            cancellationToken: Ct);

        Assert.False(reply.Reachable);
        Assert.Equal(ServiceMessageCodes.DestinationCredentialsRejected, reply.Code);
        Assert.Equal([unc], reply.Args);
        Assert.False(Directory.Exists(destination.Combine("repo")));
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
    }

    [Fact]
    public async Task A_share_the_server_does_not_have_is_unreachable()
    {
        using var destination = new TempDirectory();
        Assert.SkipWhen(LoopbackShare.UncPathOf(destination.Path) is null, LoopbackShare.SkipReason);
        await using var service = await ServiceTestHost.StartAsync();
        var path = $@"\\localhost\sb-none-{Guid.NewGuid():N}"[..30] + @"\repo";

        var reply = await service.RepositoriesClient().CheckDestinationAsync(new CheckDestinationRequest { Path = path }, cancellationToken: Ct);

        Assert.False(reply.Reachable);
        Assert.Equal(ServiceMessageCodes.DestinationUnreachable, reply.Code);
        Assert.Equal([path], reply.Args);
    }

    [Fact]
    public async Task A_share_credential_for_a_local_folder_is_refused_as_an_invalid_request()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();

        var error = await Assert.ThrowsAsync<RpcException>(async () => await service.RepositoriesClient().CheckDestinationAsync(
            new CheckDestinationRequest { Path = destination.Path, ShareCredential = new ShareCredential { UserName = "u", Password = "p" } },
            cancellationToken: Ct));

        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task An_empty_folder_holds_nothing_and_reports_the_destinations_space()
    {
        var space = new FixedDestinationSpace(free: 40L << 30, total: 500L << 30);
        await using var service = await ServiceTestHost.StartAsync(space.Replace);
        using var destination = new TempDirectory();

        var reply = await CheckAsync(service, destination.Path);

        Assert.Equal(DestinationContents.EmptyOrMissing, reply.Contents);
        Assert.Equal(40L << 30, reply.FreeBytes);
        Assert.Equal(500L << 30, reply.TotalBytes);
        Assert.Null(reply.RepositoryCreated);
        Assert.Equal(0, reply.SnapshotCount);
        Assert.Null(reply.LastWritten);
    }

    [Fact]
    public async Task A_missing_folder_holds_nothing_and_its_parents_space_is_reported()
    {
        var space = new FixedDestinationSpace(free: 1_000, total: 2_000);
        await using var service = await ServiceTestHost.StartAsync(space.Replace);
        using var destination = new TempDirectory();

        var reply = await CheckAsync(service, destination.Combine("repo"));

        Assert.Equal(DestinationContents.EmptyOrMissing, reply.Contents);
        Assert.Equal(1_000, reply.FreeBytes);
        Assert.Equal(destination.Path, space.LastPath);
    }

    [Fact]
    public async Task The_real_space_of_a_local_drive_is_reported()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();

        var reply = await CheckAsync(service, destination.Path);

        Assert.Equal(new DriveInfo(Path.GetPathRoot(destination.Path)!).TotalSize, reply.TotalBytes);
        Assert.InRange(reply.FreeBytes, 1, reply.TotalBytes);
    }

    [Fact]
    public async Task A_folder_with_other_files_is_called_out()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        Directory.CreateDirectory(destination.Combine("photos"));
        File.WriteAllText(Path.Combine(destination.Combine("photos"), "cat.jpg"), "meow");

        var reply = await CheckAsync(service, destination.Path);

        Assert.True(reply.Reachable);
        Assert.Equal(DestinationContents.OtherFiles, reply.Contents);
        Assert.Null(reply.RepositoryCreated);
    }

    [Fact]
    public async Task A_repository_is_found_with_its_created_date_snapshot_count_and_last_write_without_its_password_and_untouched()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        var source = destination.Combine("Documents");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        var created = DateTimeOffset.UtcNow;
        using (var repository = await TestRepository.InitAsync(new LocalFileSystemBackend(path), "pw", Ct))
        {
            await repository.BackupAsync(new BackupRequest([source]) { ForceReread = true }, Ct);
            File.WriteAllText(Path.Combine(source, "b.txt"), "beta");
            await repository.BackupAsync(new BackupRequest([source]) { ForceReread = true }, Ct);
        }

        var newest = Directory.EnumerateFiles(Path.Combine(path, "snapshots")).Max(File.GetLastWriteTimeUtc);
        var before = Listing(path);

        var reply = await CheckAsync(service, path);

        Assert.True(reply.Reachable);
        Assert.Equal(DestinationContents.Repository, reply.Contents);
        Assert.Equal(2, reply.SnapshotCount);
        Assert.InRange(reply.RepositoryCreated.ToDateTimeOffset(), created.AddSeconds(-5), created.AddMinutes(1));
        Assert.Equal(new DateTimeOffset(newest, TimeSpan.Zero), reply.LastWritten.ToDateTimeOffset());
        Assert.Equal(before, Listing(path));
        Assert.Empty((await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories);
    }

    [Fact]
    public async Task A_repository_without_snapshots_has_no_last_write()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        using (await TestRepository.InitAsync(new LocalFileSystemBackend(path), "pw", Ct))
        {
        }

        var reply = await CheckAsync(service, path);

        Assert.Equal(DestinationContents.Repository, reply.Contents);
        Assert.Equal(0, reply.SnapshotCount);
        Assert.NotNull(reply.RepositoryCreated);
        Assert.Null(reply.LastWritten);
    }

    [Fact]
    public async Task A_repository_on_a_share_is_found_as_the_service_sees_it()
    {
        using var destination = new TempDirectory();
        var path = destination.Combine("repo");
        var unc = LoopbackShare.UncPathOf(path);
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);
        await using var service = await ServiceTestHost.StartAsync();
        using (await TestRepository.InitAsync(new LocalFileSystemBackend(path), "pw", Ct))
        {
        }

        var reply = await CheckAsync(service, unc);

        Assert.True(reply.Reachable);
        Assert.Equal(DestinationContents.Repository, reply.Contents);
        Assert.True(reply.TotalBytes > 0);
    }

    [Fact]
    public async Task An_unreachable_destination_says_nothing_about_its_contents()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var destination = new TempDirectory();

        var reply = await CheckAsync(service, Path.Combine(destination.Combine("missing"), "repo"));

        Assert.False(reply.Reachable);
        Assert.Equal(DestinationContents.Unspecified, reply.Contents);
        Assert.Equal(0, reply.TotalBytes);
    }

    private static async Task<CheckDestinationReply> CheckAsync(ServiceTestHost service, string path) =>
        await service.RepositoriesClient().CheckDestinationAsync(new CheckDestinationRequest { Path = path }, cancellationToken: Ct);

    /// <summary>Every file and folder under <paramref name="path"/> with its size and last write time.</summary>
    /// <summary>
    /// Every entry under <paramref name="path"/> with its size and last write time, read from the entry itself: a folder's
    /// time in its parent's listing is updated lazily by NTFS, so it can change later without anything being written.
    /// </summary>
    private static string[] Listing(string path) =>
    [
        .. new DirectoryInfo(path).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
            .Select(i =>
            {
                i.Refresh();
                return $"{Path.GetRelativePath(path, i.FullName)}|{(i as FileInfo)?.Length}|{i.LastWriteTimeUtc.Ticks}";
            })
            .Order(StringComparer.Ordinal),
    ];
}
