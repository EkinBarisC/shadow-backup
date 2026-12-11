using System.Net;
using System.Runtime.InteropServices;

using Grpc.Core;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

using ShadowBackup.Contracts;
using ShadowBackup.Service.State;
using ShadowBackup.Service.Updates;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The Update check (ADR 0017) over the real service and a local fake of GitHub Releases, on a fake clock: what it
/// offers, what it ignores, how it fails and retries, and that it sends nothing about the PC.
/// </summary>
public sealed class UpdateCheckTests
{
    // Monday 1 June 2026, 10:00 UTC.
    private static readonly DateTimeOffset June1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>The architecture the service runs as, as the release's MSIs are named.</summary>
    private static readonly string Architecture = RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_newer_stable_release_is_offered_a_few_minutes_after_start_and_told_once_on_the_feed()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        var release = FakeRelease.Stable(ProductVersion.Next);
        feed.Publish(release);
        await using var service = await StartAsync(feed);
        using var events = EventFeed.Watch(service.Host.CreateChannel());
        var initial = (await events.NextAsync()).InitialState.UpdateStatus;

        await service.AdvanceAsync(TimeSpan.FromMinutes(1));
        var early = feed.LatestReleaseRequests;
        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromMinutes(4)));
        var status = await StatusAsync(service);
        await events.UntilAsync(e => e.UpdateStatusChanged is { Checking: false, LastCheckedAt: not null });

        Assert.Equal(ProductVersion.Core, initial.RunningVersion);
        Assert.True(initial.Enabled);
        Assert.Null(initial.Available);
        Assert.Equal(0, early);
        Assert.Equal(1, feed.LatestReleaseRequests);
        Assert.Equal(ProductVersion.Core, status.RunningVersion);
        Assert.Empty(status.LastError);
        Assert.NotNull(status.LastCheckedAt);
        var available = status.Available;
        Assert.NotNull(available);
        Assert.Equal(ProductVersion.Next, available.Version);
        Assert.Equal(FakeGitHubReleases.ReleasePageUrl($"v{ProductVersion.Next}"), available.ReleaseNotesUrl);
        Assert.Equal(release.PublishedAt, available.PublishedAt.ToDateTimeOffset());
        var msi = FakeRelease.MsiName(ProductVersion.Next, Architecture);
        Assert.Equal(msi, available.AssetName);
        Assert.Equal(release.Content(msi)!.Length, available.AssetSize);
        var told = Assert.Single(events.Received, e => e.EventCase == ServiceEvent.EventOneofCase.UpdateAvailable);
        Assert.Equal(ProductVersion.Next, told.UpdateAvailable.Version);
    }

    [Theory]
    [InlineData("the same version")]
    [InlineData("an older version")]
    [InlineData("a draft")]
    [InlineData("a pre-release")]
    [InlineData("a pre-release version not marked as one")]
    [InlineData("a release without SHA256SUMS")]
    [InlineData("a release whose SHA256SUMS does not list its MSI")]
    [InlineData("a release without an MSI for this architecture")]
    public async Task A_release_that_is_not_newer_stable_and_complete_for_this_architecture_is_not_offered(string why)
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(why switch
        {
            "the same version" => FakeRelease.Stable(ProductVersion.Core),
            "an older version" => FakeRelease.Stable("0.0.9"),
            "a draft" => FakeRelease.Stable(ProductVersion.Next) with { Draft = true },
            "a pre-release" => FakeRelease.Stable(ProductVersion.Next) with { PreRelease = true },
            "a pre-release version not marked as one" => FakeRelease.Stable(ProductVersion.Next) with { Tag = $"v{ProductVersion.Next}-rc.1" },
            "a release without SHA256SUMS" => FakeRelease.Stable(ProductVersion.Next) with { ChecksumsListed = null },
            "a release whose SHA256SUMS does not list its MSI" => FakeRelease.Stable(ProductVersion.Next) with { ChecksumsListed = [] },
            _ => FakeRelease.Stable(ProductVersion.Next, Architecture == "x64" ? "arm64" : "x64"),
        });
        await using var service = await StartAsync(feed);

        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromMinutes(5)));
        var status = await StatusAsync(service);

        Assert.True(status.Available is null, $"{why} is offered");
        Assert.Empty(status.LastError);
        Assert.NotNull(status.LastCheckedAt);
        Assert.Equal(1, feed.LatestReleaseRequests);
    }

    [Theory]
    [InlineData("x64")]
    [InlineData("arm64")]
    public async Task The_MSI_for_the_service_architecture_is_offered_with_its_size(string architecture)
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        var release = FakeRelease.Stable("1.0.0", "x64", "arm64");
        feed.Publish(release);
        await using var service = await StartAsync(feed, new RunningRelease(new SemanticVersion(0, 9, 0, string.Empty), Of(architecture)));

        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromMinutes(5)));
        var available = (await StatusAsync(service)).Available;

        var msi = FakeRelease.MsiName("1.0.0", architecture);
        Assert.NotNull(available);
        Assert.Equal(msi, available.AssetName);
        Assert.Equal(release.Content(msi)!.Length, available.AssetSize);
    }



    [Theory]
    [InlineData("unreachable")]
    [InlineData("403")]
    [InlineData("429")]
    [InlineData("500")]
    [InlineData("malformed")]
    public async Task A_failed_check_keeps_the_offer_records_the_error_and_is_tried_again_only_at_the_next_daily_slot(string failure)
    {
        var feed = await FakeGitHubReleases.StartAsync();
        await using var stopFeed = feed;
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await StartAsync(feed);
        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromMinutes(5)));
        var firstCheck = (await StatusAsync(service)).LastCheckedAt.ToDateTimeOffset();

        switch (failure)
        {
            case "unreachable":
                await feed.DisposeAsync();
                break;
            case "malformed":
                feed.AnswerMalformed();
                break;
            default:
                feed.FailWith((HttpStatusCode)int.Parse(failure, System.Globalization.CultureInfo.InvariantCulture));
                break;
        }

        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromDays(1)));
        var failed = await StatusAsync(service);
        var checker = service.Host.Services.GetRequiredService<UpdateChecker>();
        var checks = checker.ChecksEnded;
        await service.AdvanceAsync(TimeSpan.FromHours(23));
        var meanwhile = checker.ChecksEnded;
        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromHours(1)));

        Assert.Equal(ProductVersion.Next, failed.Available?.Version);
        Assert.Equal(firstCheck.AddDays(1), failed.LastCheckedAt.ToDateTimeOffset());
        Assert.NotEmpty(failed.LastError);
        Assert.Equal(
            failure switch
            {
                "unreachable" => ServiceMessageCodes.UpdateFeedUnreachable,
                "403" or "429" => ServiceMessageCodes.UpdateFeedRateLimited,
                "500" => ServiceMessageCodes.UpdateFeedRefused,
                _ => ServiceMessageCodes.UpdateFeedMalformed,
            },
            failed.LastErrorCode);
        Assert.Equal(checks, meanwhile);
        if (failure is not "unreachable")
        {
            Assert.Equal(3, feed.LatestReleaseRequests);
        }

        if (failure is not "unreachable" and not "malformed")
        {
            Assert.Equal([$"HTTP {failure}"], failed.LastErrorArgs);
        }
    }

    [Fact]
    public async Task A_check_that_succeeds_again_clears_the_error()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.FailWith(HttpStatusCode.TooManyRequests);
        await using var service = await StartAsync(feed);
        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromMinutes(5)));
        var failed = await StatusAsync(service);

        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromDays(1)));
        var recovered = await StatusAsync(service);

        Assert.Equal(ServiceMessageCodes.UpdateFeedRateLimited, failed.LastErrorCode);
        Assert.Null(failed.Available);
        Assert.Empty(recovered.LastError);
        Assert.Empty(recovered.LastErrorCode);
        Assert.Equal(ProductVersion.Next, recovered.Available?.Version);
    }

    [Fact]
    public async Task A_version_is_told_on_the_feed_once_however_often_it_is_found_and_a_newer_one_again()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await StartAsync(feed);
        using var events = EventFeed.Watch(service.Host.CreateChannel());
        await events.NextAsync();

        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromMinutes(5)));
        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromDays(1)));
        feed.Publish(FakeRelease.Stable(ProductVersion.AfterNext));
        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromDays(1)));
        await events.UntilAsync(e => e.UpdateStatusChanged is { Checking: false, Available.Version: var version } && version == ProductVersion.AfterNext);

        Assert.Equal(
            [ProductVersion.Next, ProductVersion.AfterNext],
            events.Received.Where(e => e.EventCase == ServiceEvent.EventOneofCase.UpdateAvailable).Select(e => e.UpdateAvailable.Version));
    }

    [Fact]
    public async Task Check_now_checks_at_once_and_is_refused_again_within_a_minute()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await StartAsync(feed);
        var updates = new Contracts.Updates.UpdatesClient(service.Host.CreateChannel());

        var checkedNow = await updates.CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct);
        var refused = await Assert.ThrowsAsync<RpcException>(async () => await updates.CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct));
        await service.AdvanceAsync(TimeSpan.FromSeconds(61));
        var again = await updates.CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct);

        Assert.Equal(ProductVersion.Next, checkedNow.Available?.Version);
        Assert.False(checkedNow.Checking);
        Assert.Equal(June1, checkedNow.LastCheckedAt.ToDateTimeOffset());
        Assert.Equal(StatusCode.ResourceExhausted, refused.StatusCode);
        Assert.Equal(ServiceMessageCodes.UpdateCheckTooSoon, ErrorDetailTrailer.Of(refused)?.Code);
        Assert.Equal(June1.AddSeconds(61), again.LastCheckedAt.ToDateTimeOffset());
        Assert.Equal(2, feed.LatestReleaseRequests);
    }

    [Fact]
    public async Task With_checking_turned_off_the_service_makes_no_request_at_all()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await StartAsync(feed);
        await service.Host.StopAsync();
        await using (var db = StateDatabase.Open(service.Host.DataDirectory))
        {
            SettingFlag.UpdateCheckEnabled.Set(db, false);
            await db.SaveChangesAsync(Ct);
        }

        await service.RebootAsync(TimeSpan.Zero);
        await service.AdvanceAsync(TimeSpan.FromDays(3));
        var updates = new Contracts.Updates.UpdatesClient(service.Host.CreateChannel());
        var refused = await Assert.ThrowsAsync<RpcException>(async () => await updates.CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct));
        var status = await StatusAsync(service);

        Assert.Empty(feed.Requests);
        Assert.False(status.Enabled);
        Assert.Null(status.LastCheckedAt);
        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Assert.Equal(ServiceMessageCodes.UpdateCheckDisabled, ErrorDetailTrailer.Of(refused)?.Code);
    }

    [Fact]
    public async Task An_administrator_turns_checking_off_which_forgets_the_last_result_and_stops_every_request()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await StartAsync(feed);
        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromMinutes(5)));
        using var events = EventFeed.Watch(service.Host.CreateChannel());
        await events.NextAsync();
        var updates = new Contracts.Updates.UpdatesClient(service.Host.CreateChannel());

        var off = await updates.SetEnabledAsync(new SetUpdateCheckEnabledRequest { Enabled = false }, cancellationToken: Ct);
        var told = await events.UntilAsync(e => e.UpdateStatusChanged is not null);
        var requests = feed.Requests.Count;
        await service.AdvanceAsync(TimeSpan.FromDays(3));
        var on = await updates.SetEnabledAsync(new SetUpdateCheckEnabledRequest { Enabled = true }, cancellationToken: Ct);

        Assert.False(off.Enabled);
        Assert.Null(off.Available);
        Assert.Null(off.LastCheckedAt);
        Assert.False(told.UpdateStatusChanged.Enabled);
        Assert.Equal(requests, feed.Requests.Count);
        Assert.True(on.Enabled);
    }

    [Fact]
    public async Task Turning_checking_off_during_a_check_ends_it_and_keeps_nothing_of_it()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await StartAsync(feed);
        using var events = EventFeed.Watch(service.Host.CreateChannel());
        await events.NextAsync();
        var updates = new Contracts.Updates.UpdatesClient(service.Host.CreateChannel());
        feed.HoldLatestRelease();
        var checking = updates.CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct).ResponseAsync;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            while (feed.LatestReleaseRequests == 0)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        // The switch as Updates.SetEnabled turns it (an administrator's call; authorization is tested on its own).
        var off = await service.Host.Services.GetRequiredService<UpdateChecker>().SetEnabledAsync(false, Ct);
        var ended = await checking.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        feed.AnswerLatestRelease();
        var status = await StatusAsync(service);

        Assert.False(off.Enabled);
        Assert.False(ended.Enabled);
        Assert.False(ended.Checking);
        Assert.False(status.Enabled);
        Assert.Null(status.LastCheckedAt);
        Assert.Null(status.Available);
        Assert.DoesNotContain(events.Received, e => e.EventCase == ServiceEvent.EventOneofCase.UpdateAvailable);
    }

    [Fact]
    public async Task A_standard_user_may_not_turn_checking_off()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var feed = await FakeGitHubReleases.StartAsync();
        await using var service = await StartAsync(feed);
        var updates = new Contracts.Updates.UpdatesClient(service.Host.CreateChannel());

        var refused = await Assert.ThrowsAsync<RpcException>(async () =>
            await updates.SetEnabledAsync(new SetUpdateCheckEnabledRequest { Enabled = false }, cancellationToken: Ct));

        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
        Assert.Contains("Turning the update check on or off requires an administrator", refused.Status.Detail, StringComparison.Ordinal);
        Assert.True((await StatusAsync(service)).Enabled);
    }

    [Fact]
    public async Task Requests_carry_only_the_user_agent_and_accept_headers()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await StartAsync(feed);

        await CheckedAsync(service, () => service.AdvanceAsync(TimeSpan.FromMinutes(5)));

        // The release JSON and SHA256SUMS; never the MSI, which only "Update now" downloads.
        Assert.Equal(["/repos/owner/shadow-backup/releases/latest", $"/download/v{ProductVersion.Next}/SHA256SUMS"], feed.Requests.Select(r => r.Path));
        Assert.All(feed.Requests, request =>
        {
            Assert.Equal("GET", request.Method);
            Assert.Equal($"ShadowBackup/{ProductVersion.Core}", request.Headers["User-Agent"]);
            Assert.True(request.Headers.ContainsKey("Accept"));

            // Host and connection handling are HTTP itself; nothing else is sent (no cookie, no credentials, no IDs).
            Assert.Empty(request.Headers.Keys.Except(["Host", "User-Agent", "Accept", "Connection"], StringComparer.OrdinalIgnoreCase));
        });
        Assert.Equal(GitHubReleaseFeed.ApiMediaType, feed.Requests[0].Headers["Accept"]);
    }

    [Fact]
    public async Task The_offer_goes_away_once_the_running_version_reaches_it()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable("0.2.0"));
        var running = new RunningRelease(new SemanticVersion(0, 1, 0, string.Empty), Of(Architecture));
        await using var service = await ServiceTestHost.StartAsync(services => services.AddSingleton(_ => running), feed.Setting);
        var before = await new Contracts.Updates.UpdatesClient(service.CreateChannel()).CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct);

        // The update was installed: the service starts again as the offered version.
        running = running with { Version = new SemanticVersion(0, 2, 0, string.Empty) };
        await service.RestartAsync();
        var after = await new Contracts.Updates.UpdatesClient(service.CreateChannel()).GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct);

        Assert.Equal("0.2.0", before.Available?.Version);
        Assert.Equal("0.2.0", after.RunningVersion);
        Assert.Null(after.Available);
        Assert.NotNull(after.LastCheckedAt);
    }

    [Fact]
    public async Task A_state_database_from_before_the_update_check_migrates_to_checking_on_with_nothing_checked()
    {
        using var folder = new TempDirectory();
        await using (var context = StateDatabase.Open(folder.Path))
        {
            await context.GetService<IMigrator>().MigrateAsync("20261208000000_TriggerDetailsCodes", Ct);
        }

        await using var service = await ServiceTestHost.StartAsync($"{ServiceSettings.SectionName}:{nameof(ServiceSettings.DataDirectory)}={folder.Path}");
        var status = await new Contracts.Updates.UpdatesClient(service.CreateChannel()).GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct);

        Assert.True(status.Enabled);
        Assert.Null(status.LastCheckedAt);
        Assert.Null(status.Available);
        await using var db = StateDatabase.Open(folder.Path);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public async Task The_installers_UPDATECHECK_0_turns_checking_off_at_the_next_start_once()
    {
        var key = $@"Software\ShadowBackupTests\{Guid.NewGuid():N}";
        using (var options = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key))
        {
            options.SetValue("UpdateCheck", 0, Microsoft.Win32.RegistryValueKind.DWord);
        }

        try
        {
            await using var feed = await FakeGitHubReleases.StartAsync();
            var setting = $"{ServiceSettings.SectionName}:{nameof(ServiceSettings.InstallerOptionsKey)}=HKEY_CURRENT_USER\\{key}";
            await using var service = await ServiceTestHost.StartAsync(feed.Setting, setting);
            var updates = new Contracts.Updates.UpdatesClient(service.CreateChannel());
            var installed = await updates.GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct);
            using var left = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key);
            var instruction = left?.GetValue("UpdateCheck");

            // An administrator turns it on again: the next start keeps their choice.
            await using (var db = StateDatabase.Open(service.DataDirectory))
            {
                SettingFlag.UpdateCheckEnabled.Set(db, true);
                await db.SaveChangesAsync(Ct);
            }

            await service.RestartAsync();
            var restarted = await new Contracts.Updates.UpdatesClient(service.CreateChannel()).GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct);

            Assert.False(installed.Enabled);
            Assert.Null(instruction);
            Assert.True(restarted.Enabled);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree($@"Software\ShadowBackupTests", throwOnMissingSubKey: false);
        }
    }

    /// <summary>The service on a fake clock at <see cref="June1"/>, pointed at <paramref name="feed"/>.</summary>
    private static Task<ScheduledService> StartAsync(FakeGitHubReleases feed, RunningRelease? running = null) =>
        ScheduledService.StartAsync(
            June1,
            TimeZoneInfo.Utc,
            services =>
            {
                if (running is not null)
                {
                    services.AddSingleton(running);
                }
            },
            feed.Setting);

    /// <summary>The architecture an MSI's name gives (<c>x64</c>, <c>arm64</c>).</summary>
    private static ReleaseArchitecture Of(string architecture) => architecture == "arm64" ? ReleaseArchitecture.Arm64 : ReleaseArchitecture.X64;

    /// <summary>Does <paramref name="act"/> and waits until the update check it starts has ended.</summary>
    private static async Task CheckedAsync(ScheduledService service, Func<Task> act)
    {
        var checker = service.Host.Services.GetRequiredService<UpdateChecker>();
        var before = checker.ChecksEnded;
        await act();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (checker.ChecksEnded == before)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static Task<UpdateStatus> StatusAsync(ScheduledService service) =>
        new Contracts.Updates.UpdatesClient(service.Host.CreateChannel()).GetStatusAsync(new GetUpdateStatusRequest(), cancellationToken: Ct).ResponseAsync;
}
