using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

using Grpc.Core;

using Microsoft.Extensions.DependencyInjection;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Updates;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// "Update now"'s download (<c>Updates.Download</c>, ADR 0017) over the real service and a local fake of GitHub Releases:
/// it streams progress, verifies the MSI against <c>SHA256SUMS</c> and keeps it where only administrators can change it.
/// </summary>
public sealed class UpdateDownloadTests
{
    /// <summary>The architecture the service runs as, as the release's MSIs are named.</summary>
    private static readonly string Architecture = RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Download_streams_progress_and_ends_with_the_verified_MSI_in_the_Updates_folder()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        var release = FakeRelease.Stable(ProductVersion.Next);
        feed.Publish(release);
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        var updates = await OfferedAsync(service);

        var messages = await DownloadAsync(updates, Ct);

        var msi = FakeRelease.MsiName(ProductVersion.Next, Architecture);
        var size = release.Content(msi)!.Length;
        var last = messages[^1];
        Assert.Equal(Path.Join(service.DataDirectory, "Updates", msi), last.VerifiedPath);
        Assert.Equal(release.Content(msi), await File.ReadAllBytesAsync(last.VerifiedPath, Ct));
        Assert.All(messages, m => Assert.Equal(ProductVersion.Next, m.Version));
        Assert.All(messages, m => Assert.Equal(size, m.TotalBytes));
        Assert.Equal(size, last.BytesReceived);
        Assert.All(messages[..^1], m => Assert.Empty(m.VerifiedPath));
        Assert.Equal(messages.Select(m => m.BytesReceived).Order(), messages.Select(m => m.BytesReceived));
        Assert.Equal(last.VerifiedPath, (await updates.GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct)).DownloadedPath);
        Assert.Equal(1, feed.MsiRequests);
    }

    [Fact]
    public async Task A_download_that_does_not_match_its_checksum_is_deleted_and_the_call_fails()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        var msi = FakeRelease.MsiName(ProductVersion.Next, Architecture);
        feed.Publish(FakeRelease.Stable(ProductVersion.Next) with { Corrupted = new HashSet<string> { msi } });
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        var updates = await OfferedAsync(service);

        var failed = await Assert.ThrowsAsync<RpcException>(() => DownloadAsync(updates, Ct));

        Assert.Equal(StatusCode.FailedPrecondition, failed.StatusCode);
        Assert.Equal(ServiceMessageCodes.UpdateChecksumMismatch, ErrorDetailTrailer.Of(failed)?.Code);
        Assert.Equal([msi], ErrorDetailTrailer.Of(failed)?.Args);
        Assert.Empty(Directory.GetFiles(Path.Join(service.DataDirectory, "Updates")));
        Assert.Empty((await updates.GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct)).DownloadedPath);
    }

    [Fact]
    public async Task Download_is_refused_when_no_update_is_on_offer()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Core));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        var updates = new Contracts.Updates.UpdatesClient(service.CreateChannel());
        await updates.CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct);

        var refused = await Assert.ThrowsAsync<RpcException>(() => DownloadAsync(updates, Ct));

        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Equal(ServiceMessageCodes.UpdateNotAvailable, ErrorDetailTrailer.Of(refused)?.Code);
        Assert.Equal(0, feed.MsiRequests);
    }

    [Fact]
    public async Task A_cancelled_download_stops_leaves_nothing_behind_and_can_be_started_again()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        var release = FakeRelease.Stable(ProductVersion.Next);
        feed.Publish(release);
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        var updates = await OfferedAsync(service);
        var downloader = service.Services.GetRequiredService<UpdateDownloader>();
        feed.HoldDownloadsAfter(1000);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using (var call = updates.Download(new DownloadUpdateRequest(), cancellationToken: cancel.Token))
        {
            Assert.True(await call.ResponseStream.MoveNext(Ct));
            await cancel.CancelAsync();
        }

        await UntilAsync(() => downloader.DownloadsEnded == 1);
        var afterCancel = Directory.GetFiles(Path.Join(service.DataDirectory, "Updates"));
        var status = await updates.GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct);
        feed.ReleaseDownloads();
        var again = await DownloadAsync(updates, Ct);

        Assert.Empty(afterCancel);
        Assert.Empty(status.DownloadedPath);
        Assert.Equal(release.Content(FakeRelease.MsiName(ProductVersion.Next, Architecture)), await File.ReadAllBytesAsync(again[^1].VerifiedPath, Ct));
        Assert.Equal(2, feed.MsiRequests);
    }

    [Fact]
    public async Task A_second_caller_joins_the_download_in_progress()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        var release = FakeRelease.Stable(ProductVersion.Next);
        feed.Publish(release);
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        var updates = await OfferedAsync(service);
        feed.HoldDownloadsAfter(1000);

        using var first = updates.Download(new DownloadUpdateRequest(), cancellationToken: Ct);
        Assert.True(await first.ResponseStream.MoveNext(Ct));
        using var second = updates.Download(new DownloadUpdateRequest(), cancellationToken: Ct);
        Assert.True(await second.ResponseStream.MoveNext(Ct));
        var joined = second.ResponseStream.Current;
        feed.ReleaseDownloads();
        var firstPath = await VerifiedPathAsync(first);
        var secondPath = await VerifiedPathAsync(second);

        Assert.Equal(ProductVersion.Next, joined.Version);
        Assert.Empty(joined.VerifiedPath);
        Assert.Equal(firstPath, secondPath);
        Assert.Equal(1, feed.MsiRequests);
    }

    [Fact]
    public async Task Only_the_newest_verified_download_is_kept()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var scheduled = await ScheduledService.StartAsync(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc, settings: feed.Setting);
        var service = scheduled.Host;
        var updates = await OfferedAsync(service);
        var older = (await DownloadAsync(updates, Ct))[^1].VerifiedPath;
        var log = Path.Join(service.DataDirectory, "Updates", $"install-{ProductVersion.Next}.log");
        await File.WriteAllTextAsync(log, "msiexec's log", Ct);

        feed.Publish(FakeRelease.Stable(ProductVersion.AfterNext));
        await scheduled.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(ProductVersion.AfterNext, (await updates.CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct)).Available.Version);
        var newer = (await DownloadAsync(updates, Ct))[^1].VerifiedPath;

        Assert.Equal(
            [log, newer],
            Directory.GetFiles(Path.Join(service.DataDirectory, "Updates")).Order(StringComparer.OrdinalIgnoreCase));
        Assert.False(File.Exists(older));
        Assert.Equal(newer, (await updates.GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct)).DownloadedPath);
    }

    [Fact]
    public async Task A_file_that_no_longer_matches_its_checksum_is_not_reported_as_a_verified_download()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        var updates = await OfferedAsync(service);
        var path = (await DownloadAsync(updates, Ct))[^1].VerifiedPath;
        var verified = await updates.GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct);

        // Same name and size, other bytes: what a damaged disk or an administrator's mistake leaves. Its modified time
        // stays too, as it does for a change within one tick of the clock or one that sets the time back.
        var modified = File.GetLastWriteTimeUtc(path);
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes, Ct);
        File.SetLastWriteTimeUtc(path, modified);
        var changed = await updates.GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct);
        await service.RestartAsync();
        updates = new Contracts.Updates.UpdatesClient(service.CreateChannel());
        var restarted = await updates.GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct);

        Assert.Equal(path, verified.DownloadedPath);
        Assert.Empty(changed.DownloadedPath);
        Assert.Empty(restarted.DownloadedPath);
    }

    [Fact]
    public async Task A_verified_download_survives_a_restart_and_is_not_downloaded_again()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        var updates = await OfferedAsync(service);
        var path = (await DownloadAsync(updates, Ct))[^1].VerifiedPath;

        await service.RestartAsync();
        updates = new Contracts.Updates.UpdatesClient(service.CreateChannel());
        var status = await updates.GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct);
        var again = await DownloadAsync(updates, Ct);

        Assert.Equal(path, status.DownloadedPath);
        Assert.Equal(path, again[^1].VerifiedPath);
        Assert.Equal(1, feed.MsiRequests);
    }

    [Fact]
    public async Task The_Updates_folder_lets_users_read_but_only_the_service_SYSTEM_and_Administrators_write()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        var updates = await OfferedAsync(service);
        var path = (await DownloadAsync(updates, Ct))[^1].VerifiedPath;

        var folder = new DirectoryInfo(Path.GetDirectoryName(path)!).GetAccessControl();
        Assert.True(folder.AreAccessRulesProtected, "The folder must not inherit the parent's ACL.");
        AssertOnlyAdministratorsWrite(folder);
        AssertOnlyAdministratorsWrite(new FileInfo(path).GetAccessControl());
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        Assert.Contains(
            folder.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            rule => rule.IdentityReference == users && rule.AccessControlType == AccessControlType.Allow && rule.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute));
    }

    /// <summary>
    /// Every right beyond reading belongs to the service account (this test process; SYSTEM when installed), SYSTEM or
    /// Administrators.
    /// </summary>
    private static void AssertOnlyAdministratorsWrite(FileSystemSecurity security)
    {
        using var current = WindowsIdentity.GetCurrent();
        SecurityIdentifier[] writers = [current.User!, new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null)];
        const FileSystemRights Read = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;
        Assert.All(
            security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Where(rule => rule.AccessControlType == AccessControlType.Allow),
            rule => Assert.True(
                writers.Contains(rule.IdentityReference) || (rule.FileSystemRights & ~Read) == 0,
                $"{rule.IdentityReference} may {rule.FileSystemRights}"));
    }

    private static async Task<string> VerifiedPathAsync(AsyncServerStreamingCall<UpdateDownloadProgress> call)
    {
        var last = call.ResponseStream.Current;
        while (await call.ResponseStream.MoveNext(Ct))
        {
            last = call.ResponseStream.Current;
        }

        return last.VerifiedPath;
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    /// <summary>The service with an update on offer (found by "Check now"); its Updates client.</summary>
    private static async Task<Contracts.Updates.UpdatesClient> OfferedAsync(ServiceTestHost service)
    {
        var updates = new Contracts.Updates.UpdatesClient(service.CreateChannel());
        var status = await updates.CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct);
        Assert.NotNull(status.Available);
        Assert.Empty(status.DownloadedPath);
        return updates;
    }

    /// <summary>Every message of a whole download.</summary>
    private static async Task<List<UpdateDownloadProgress>> DownloadAsync(Contracts.Updates.UpdatesClient updates, CancellationToken cancellationToken)
    {
        using var call = updates.Download(new DownloadUpdateRequest(), cancellationToken: cancellationToken);
        var messages = new List<UpdateDownloadProgress>();
        while (await call.ResponseStream.MoveNext(cancellationToken))
        {
            messages.Add(call.ResponseStream.Current);
        }

        return messages;
    }
}
