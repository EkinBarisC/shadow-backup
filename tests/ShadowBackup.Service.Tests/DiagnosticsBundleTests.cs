using System.IO.Compression;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

using Grpc.Core;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// <c>Diagnostics.CreateBundle</c> (ADR 0018): environment info and the state schema version for everyone; the service's
/// logs and every account's runs for an administrator, only the caller's own runs for a standard user; never a secret.
/// Each CI leg asserts its own role.
/// </summary>
public sealed class DiagnosticsBundleTests : IDisposable
{
    private const string Password = "diagnostics-test-password-7f3a9c";

    private const string OtherAccount = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string CurrentSid => WindowsIdentity.GetCurrent().User!.Value;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_bundle_holds_the_environment_the_service_settings_and_the_state_schema_version()
    {
        await using var service = await ServiceTestHost.StartAsync();

        using var bundle = await CreateBundleAsync(service);

        using var environment = ReadJson(bundle, "environment.json");
        var root = environment.RootElement;
        Assert.Equal(ProductVersion.Core, root.GetProperty("service").GetProperty("version").GetString());
        Assert.Equal(ServiceProtocol.Version, root.GetProperty("service").GetProperty("protocolVersion").GetUInt32());
        Assert.Contains("Windows", root.GetProperty("os").GetProperty("description").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Environment.OSVersion.Version.ToString(), root.GetProperty("os").GetProperty("version").GetString());
        Assert.Equal(service.PipeName, root.GetProperty("settings").GetProperty("pipeName").GetString());
        Assert.Equal(service.DataDirectory, root.GetProperty("settings").GetProperty("dataDirectory").GetString());
        Assert.Equal(Elevation.IsElevated, root.GetProperty("caller").GetProperty("isAdministrator").GetBoolean());

        // The latest applied migration's ID ("20261206004100_Maintenance"): a timestamp and a name, nothing secret.
        Assert.Matches(@"^\d{14}_\w+$", root.GetProperty("state").GetProperty("schemaVersion").GetString());
    }

    [Fact]
    public async Task An_administrators_bundle_holds_the_service_logs_and_every_accounts_runs()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var own = await BackUpAsync(service);
        var theirs = await PlantRunOfAnotherAccountAsync(service);

        using var bundle = await CreateBundleAsync(service);

        var log = Assert.Single(bundle.Entries, e => e.FullName.StartsWith("logs/service-", StringComparison.Ordinal));
        Assert.Contains(service.PipeName, ReadText(log), StringComparison.Ordinal);
        Assert.Equal([theirs, own], RunIds(bundle));
    }

    [Fact]
    public async Task A_standard_users_bundle_holds_only_their_own_runs_and_no_service_logs()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var own = await BackUpAsync(service);
        await PlantRunOfAnotherAccountAsync(service);

        using var bundle = await CreateBundleAsync(service);

        Assert.DoesNotContain(bundle.Entries, e => e.FullName.StartsWith("logs/", StringComparison.Ordinal));
        Assert.Equal([own], RunIds(bundle));
        Assert.DoesNotContain(OtherAccount, AllText(bundle), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restore_run_in_the_bundle_holds_its_kept_both_count_beside_the_other_restore_counts()
    {
        await using var service = await ServiceTestHost.StartAsync();
        await using (var db = StateDatabase.Open(service.DataDirectory))
        {
            db.Runs.Add(new State.RunRecord
            {
                Id = Guid.NewGuid(),
                Kind = State.RunKindValue.Restore,
                Status = State.RunStatusValue.Succeeded,
                Trigger = "manual",
                OwnerSid = CurrentSid,
                RepositoryName = "laptop",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                EndedAt = DateTimeOffset.UtcNow,
                Files = 5,
                FilesSkipped = 1,
                FilesFailed = 0,
                FilesKeptBoth = 2,
            });
            await db.SaveChangesAsync(Ct);
        }

        using var bundle = await CreateBundleAsync(service);

        using var runs = ReadJson(bundle, "runs.json");
        var run = Assert.Single(runs.RootElement.EnumerateArray());
        Assert.Equal(1, run.GetProperty("filesSkipped").GetInt64());
        Assert.Equal(2, run.GetProperty("filesKeptBoth").GetInt64());
    }

    [Fact]
    public async Task An_administrators_bundle_holds_the_update_status_and_the_newest_MSI_log()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await PrepareUpdateAsync(service);

        using var bundle = await CreateBundleAsync(service);

        using var updates = ReadJson(bundle, "updates.json");
        Assert.Equal(ProductVersion.Core, updates.RootElement.GetProperty("runningVersion").GetString());
        Assert.True(updates.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(ProductVersion.Next, updates.RootElement.GetProperty("available").GetProperty("version").GetString());
        Assert.EndsWith(".msi", updates.RootElement.GetProperty("downloadedPath").GetString(), StringComparison.Ordinal);
        var log = Assert.Single(bundle.Entries, e => e.FullName.StartsWith("updates/", StringComparison.Ordinal));
        Assert.Equal("updates/install-0.2.0-newer.log", log.FullName);
        Assert.Contains("the newer msiexec log", ReadText(log), StringComparison.Ordinal);
        Assert.DoesNotContain(bundle.Entries, e => e.FullName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_standard_users_bundle_holds_no_update_status_or_MSI_log()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(feed.Setting);
        await PrepareUpdateAsync(service);

        using var bundle = await CreateBundleAsync(service);

        Assert.Null(bundle.GetEntry("updates.json"));
        Assert.DoesNotContain(bundle.Entries, e => e.FullName.StartsWith("updates/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_password_recovery_key_share_credential_key_blob_or_file_content_appears_in_the_bundle()
    {
        await using var feed = await FakeGitHubReleases.StartAsync();
        feed.Publish(FakeRelease.Stable(ProductVersion.Next));
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive, feed.Setting);
        await PrepareUpdateAsync(service);
        const string content = "file-content-that-must-stay-private-5b1e";
        var source = Directory.CreateDirectory(_temp.Combine("Documents")).FullName;
        File.WriteAllText(Path.Join(source, "secret.txt"), content);
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);

        // A run that hands out a recovery key, a backup of the file, and a share credential the service was given.
        var repositories = service.RepositoriesClient();
        var recoveryKey = (await repositories.NewRecoveryKeyAsync(new NewRecoveryKeyRequest { Repository = "laptop" }, cancellationToken: Ct)).RecoveryKey;
        var backup = await service.Cli().RunAsync("backup", source, "--repo", "laptop");
        Assert.Equal(ExitCode.Success, backup.ExitCode);
        const string sharePassword = "share-password-that-must-stay-private-9d2c";
        const string shareUser = "share-user-4e8b";
        await Assert.ThrowsAsync<RpcException>(async () => await repositories.AddAsync(
            new AddRepositoryRequest
            {
                Path = $@"\\127.0.0.1\shadow-backup-no-such-share-{Guid.NewGuid():N}\repo",
                Password = Password,
                ShareCredential = new ShareCredential { UserName = shareUser, Password = sharePassword },
            },
            cancellationToken: Ct));

        byte[] protectedKey;
        await using (var db = StateDatabase.Open(service.DataDirectory))
        {
            protectedKey = db.Repositories.Single().ProtectedMasterKey!;
        }

        using var bundle = await CreateBundleAsync(service);

        var text = AllText(bundle);
        Assert.Contains("laptop", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, text, StringComparison.Ordinal);
        Assert.DoesNotContain(recoveryKey, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(recoveryKey.Replace("-", string.Empty, StringComparison.Ordinal), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(sharePassword, text, StringComparison.Ordinal);
        Assert.DoesNotContain(shareUser, text, StringComparison.Ordinal);
        Assert.DoesNotContain(content, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(protectedKey), text, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(protectedKey), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(bundle.Entries, e => e.FullName.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".entropy", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// An update found, downloaded, and two msiexec logs in the Updates folder (an older install's and a newer one's), as
    /// "Update now" leaves them.
    /// </summary>
    private static async Task PrepareUpdateAsync(ServiceTestHost service)
    {
        var updates = new Contracts.Updates.UpdatesClient(service.CreateChannel());
        await updates.CheckNowAsync(new CheckForUpdatesRequest(), cancellationToken: Ct);
        using (var download = updates.Download(new DownloadUpdateRequest(), cancellationToken: Ct))
        {
            Assert.NotEmpty((await download.ResponseStream.ReadAllAsync(Ct).LastAsync(Ct)).VerifiedPath);
        }

        var folder = Path.Join(service.DataDirectory, "Updates");
        var older = Path.Join(folder, "install-0.1.5-older.log");
        await File.WriteAllTextAsync(older, "the older msiexec log", Encoding.Unicode, Ct);
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-1));
        await File.WriteAllTextAsync(Path.Join(folder, "install-0.2.0-newer.log"), "the newer msiexec log", Encoding.Unicode, Ct);
    }

    /// <summary>Calls <c>Diagnostics.CreateBundle</c> and opens the zip its chunks make up.</summary>
    private static async Task<ZipArchive> CreateBundleAsync(ServiceTestHost service)
    {
        var client = new Diagnostics.DiagnosticsClient(service.CreateChannel());
        using var call = client.CreateBundle(new CreateBundleRequest(), cancellationToken: Ct);
        var zip = new MemoryStream();
        while (await call.ResponseStream.MoveNext(Ct))
        {
            call.ResponseStream.Current.Data.WriteTo(zip);
        }

        zip.Position = 0;
        return new ZipArchive(zip, ZipArchiveMode.Read);
    }

    /// <summary>Backs up a small folder as the caller; returns the run's ID.</summary>
    private async Task<string> BackUpAsync(ServiceTestHost service)
    {
        var source = Directory.CreateDirectory(_temp.Combine("Documents")).FullName;
        File.WriteAllText(Path.Join(source, "a.txt"), "alpha");
        await service.RegisterRepositoryAsync(_temp.Combine("repo"), "laptop", Password);
        var result = await service.Cli().RunAsync("backup", source, "--repo", "laptop");
        Assert.Equal(ExitCode.Success, result.ExitCode);
        var runs = await service.RunsClient().ListAsync(new ListRunsRequest(), cancellationToken: Ct);
        return Assert.Single(runs.Runs, r => r.OwnerSid == CurrentSid).Id;
    }

    /// <summary>A run another account made yesterday, planted in the state database.</summary>
    private static async Task<string> PlantRunOfAnotherAccountAsync(ServiceTestHost service)
    {
        var id = Guid.NewGuid();
        await using var db = StateDatabase.Open(service.DataDirectory);
        db.Runs.Add(new State.RunRecord
        {
            Id = id,
            Kind = State.RunKindValue.Backup,
            Status = State.RunStatusValue.Succeeded,
            Trigger = "manual",
            OwnerSid = OtherAccount,
            RepositoryName = "theirs",
            StartedAt = DateTimeOffset.UtcNow.AddDays(-1),
            EndedAt = DateTimeOffset.UtcNow.AddDays(-1).AddMinutes(1),
        });
        await db.SaveChangesAsync(Ct);
        return id.ToString("D");
    }

    /// <summary>The IDs of the runs in <c>runs.json</c>, oldest first.</summary>
    private static List<string> RunIds(ZipArchive bundle)
    {
        using var runs = ReadJson(bundle, "runs.json");
        return [.. runs.RootElement.EnumerateArray().Select(r => r.GetProperty("id").GetString()!).Reverse()];
    }

    private static JsonDocument ReadJson(ZipArchive bundle, string name) =>
        JsonDocument.Parse(ReadText(bundle.GetEntry(name) ?? throw new InvalidOperationException($"The bundle has no {name}.")));

    private static string ReadText(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Every entry's text, one after another: what a secret would have to hide in.</summary>
    private static string AllText(ZipArchive bundle) =>
        string.Join('\n', bundle.Entries.Select(e => e.FullName + "\n" + ReadText(e)));
}
