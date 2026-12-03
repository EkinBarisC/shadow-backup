using System.Security.Principal;

using Grpc.Core;

using ShadowBackup.Contracts;
using ShadowBackup.Storage;
using ShadowBackup.Windows;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// Run-time owner checks (ADR 0008): a standard user's backup through the service reads only what that user may read,
/// checked per entry with the caller's token (manual backups) or an S4U token of the plan owner (plan runs, also while
/// the owner is logged off). Administrators' backups are not checked. Another account to own a plan can only be
/// created elevated, so those legs skip otherwise; the S4U token itself needs no privilege.
/// </summary>
public sealed class OwnerEnforcementTests : IDisposable
{
    private const string Password = "correct horse battery staple";

    private static readonly SecurityIdentifier Network = new(WellKnownSidType.NetworkSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SecurityIdentifier CurrentSid => WindowsIdentity.GetCurrent().User!;

    /// <summary>Whether the current account is in Administrators (elevated or not): its plans are not checked.</summary>
    private static bool CurrentAccountIsAdministrator
    {
        get
        {
            using var token = IdentificationToken.OfAccount(CurrentSid);
            return new WindowsPrincipal(token).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task A_standard_users_backup_skips_what_they_cannot_read_with_a_warning_naming_it_and_completes_with_warnings()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        var denied = Path.Combine(source, "Private");
        using var deny = Acl.Deny(denied, CurrentSid);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);

        var result = await service.Cli().RunAsync("backup", source, "--repo", "laptop");

        Assert.Equal(ExitCode.CompletedWithWarnings, result.ExitCode);
        Assert.Contains($"warning: {denied}: Skipped: {WindowsIdentity.GetCurrent().Name} may not read this folder", result.Error, StringComparison.Ordinal);
        Assert.Contains("Warnings: 1", result.Output, StringComparison.Ordinal);
        Assert.Equal([@"Documents\a.txt", @"Documents\sub", @"Documents\sub\b.txt"], await FilesInSnapshotAsync(path));
    }

    [Fact]
    public async Task A_backup_is_checked_with_the_callers_own_token_so_it_skips_what_only_the_service_could_read()
    {
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        var guarded = Path.Combine(source, "Guarded");
        RestrictedCaller.DenyToRestrictedCallers(guarded);
        File.WriteAllText(Path.Combine(guarded, "d.txt"), "delta");
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        using var restricted = RestrictedCaller.Create();
        using var channel = restricted.CreateChannel(service.PipeName);

        var events = await BackUpAsync(new Contracts.Runs.RunsClient(channel), source);

        Assert.Equal(RunStatus.CompletedWithWarnings, events[^1].Ended.Status);
        var warning = Assert.Single(events, e => e.EventCase == RunEvent.EventOneofCase.Warning).Warning;
        Assert.Equal(guarded, warning.Path);
        Assert.StartsWith("Skipped: ", warning.Message, StringComparison.Ordinal);
        Assert.Equal(ServiceMessageCodes.FolderNotReadable, warning.Code);
        Assert.Single(warning.Args);
        Assert.DoesNotContain(@"Documents\Guarded\d.txt", await FilesInSnapshotAsync(path, events[^1].Ended.SnapshotId));

        // The same backup by the unrestricted account (as the service process runs) stores it.
        var unrestricted = await BackUpAsync(service.RunsClient(), source);
        Assert.Equal(RunStatus.Succeeded, unrestricted[^1].Ended.Status);
        Assert.Contains(@"Documents\Guarded\d.txt", await FilesInSnapshotAsync(path, unrestricted[^1].Ended.SnapshotId));
    }

    [Fact]
    public async Task A_plan_of_an_administrator_account_is_not_checked()
    {
        Assert.SkipUnless(CurrentAccountIsAdministrator, "Needs the test account to be in Administrators (elevated or not).");
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");

        // This process reads it; the owner's S4U token (a network logon) may not, so only an unchecked run stores it.
        using var deny = Acl.Deny(Path.Combine(source, "Private"), Network);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("plan", "create", "Docs", source, "--repo", "laptop")).ExitCode);

        var result = await service.Cli().RunAsync("plan", "run", "Docs");

        Assert.True(result.ExitCode == ExitCode.Success, result.Error);
        Assert.Contains(@"Documents\Private\c.txt", await FilesInSnapshotAsync(path));
    }

    [Fact]
    public async Task A_plan_of_a_standard_account_skips_what_the_owner_cannot_read_while_they_are_logged_off()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        using var owner = LocalTestAccount.Create();
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        using var share = Acl.Allow(source, Users);
        var adminsOnly = Path.Combine(source, "Private");
        using var protect = Acl.OnlyAdministrators(adminsOnly);
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        await AddPlanAsync(service, owner.Sid, "Theirs", source);

        var result = await service.Cli().RunAsync("plan", "run", "Theirs");

        Assert.Equal(ExitCode.CompletedWithWarnings, result.ExitCode);
        Assert.Contains($"warning: {adminsOnly}: Skipped: {Environment.MachineName}\\{owner.Name} may not read this folder", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([@"Documents\a.txt", @"Documents\sub", @"Documents\sub\b.txt"], await FilesInSnapshotAsync(path));
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        Assert.Equal(owner.Sid.Value, Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct)).OwnerSid);
    }

    [Fact]
    public async Task An_administrators_plan_and_backup_read_what_only_administrators_may_read()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        using var protect = Acl.OnlyAdministrators(Path.Combine(source, "Private"));
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        await AddPlanAsync(service, CurrentSid, "Mine", source);

        var planRun = await service.Cli().RunAsync("plan", "run", "Mine");
        var backup = await service.Cli().RunAsync("backup", source, "--repo", "laptop");

        Assert.True(planRun.ExitCode == ExitCode.Success, planRun.Error);
        Assert.True(backup.ExitCode == ExitCode.Success, backup.Error);
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        foreach (var snapshot in await repository.ListSnapshotsAsync(cancellationToken: Ct))
        {
            var listing = await repository.ListTreeAsync(new TreeListRequest(snapshot.Id) { Recursive = true }, Ct);
            Assert.Contains(listing.Entries, entry => entry.Path == @"Documents\Private\c.txt");
        }
    }

    [Fact]
    public async Task A_plan_whose_owner_cannot_be_logged_on_fails_without_backing_anything_up()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        using var owner = LocalTestAccount.Create();
        owner.Disable();
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        var source = CreateSource("Documents");
        var path = _temp.Combine("repo");
        await service.RegisterRepositoryAsync(path, "laptop", Password);
        await AddPlanAsync(service, owner.Sid, "Theirs", source);

        var result = await service.Cli().RunAsync("plan", "run", "Theirs");

        Assert.Equal(ExitCode.Failure, result.ExitCode);
        Assert.Contains("to check what it may read: the account is disabled.", result.Error, StringComparison.Ordinal);
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        Assert.Empty(await repository.ListSnapshotsAsync(cancellationToken: Ct));
    }

    private static async Task AddPlanAsync(ServiceTestHost service, SecurityIdentifier owner, string name, string source)
    {
        var repository = (await service.RepositoriesClient().ListAsync(new ListRepositoriesRequest(), cancellationToken: Ct)).Repositories[0];
        await using var db = StateDatabase.Open(service.DataDirectory);
        db.Plans.Add(new State.PlanRecord
        {
            Id = Guid.NewGuid(),
            OwnerSid = owner.Value,
            Name = name,
            RepositoryId = Guid.Parse(repository.Id),
            Sources = [source],
            KeepDaily = 30,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Backs up <paramref name="source"/> into "laptop" through <paramref name="client"/>; every event of the run.</summary>
    private static async Task<List<RunEvent>> BackUpAsync(Contracts.Runs.RunsClient client, string source)
    {
        using var call = client.Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        var events = new List<RunEvent>();
        await foreach (var runEvent in call.ResponseStream.ReadAllAsync(Ct))
        {
            events.Add(runEvent);
        }

        return events;
    }

    /// <summary>Every path below the top level in the repository's only snapshot, or in <paramref name="snapshotId"/>.</summary>
    private static async Task<List<string>> FilesInSnapshotAsync(string path, string? snapshotId = null)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(path), Credential.FromPassword(Password), Ct);
        var id = snapshotId ?? Assert.Single(await repository.ListSnapshotsAsync(cancellationToken: Ct)).Id;
        var listing = await repository.ListTreeAsync(new TreeListRequest(id) { Recursive = true }, Ct);
        return [.. listing.Entries.Where(entry => entry.Path.Contains('\\', StringComparison.Ordinal)).Select(entry => entry.Path)];
    }

    /// <summary>Documents\a.txt, Documents\sub\b.txt and Documents\Private\c.txt.</summary>
    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        Directory.CreateDirectory(Path.Combine(source, "Private"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta");
        File.WriteAllText(Path.Combine(source, "Private", "c.txt"), "gamma");
        return source;
    }
}
