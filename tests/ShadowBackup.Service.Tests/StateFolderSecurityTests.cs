using System.Security.AccessControl;
using System.Security.Principal;

namespace ShadowBackup.Service.Tests;

public sealed class StateFolderSecurityTests
{
    [Fact]
    public async Task The_state_folder_admits_only_the_service_account_SYSTEM_and_Administrators()
    {
        await using var service = await ServiceTestHost.StartAsync();

        AssertLockedDown(service.DataDirectory);
    }

    [Fact]
    public async Task The_state_database_inherits_the_locked_down_folder_acl()
    {
        await using var service = await ServiceTestHost.StartAsync();

        var database = Path.Combine(service.DataDirectory, "state.db");
        Assert.True(File.Exists(database));
        var rules = new FileInfo(database).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        Assert.All(rules, rule => Assert.Contains(rule.IdentityReference, AllowedAccounts()));
    }

    [Fact]
    public async Task The_Vss_Net_marker_folder_is_locked_down_too()
    {
        await using var service = await ServiceTestHost.StartAsync();

        AssertLockedDown(service.VssStateDirectory);
    }

    [Fact]
    public async Task A_state_folder_that_already_grants_everyone_access_is_locked_down_at_startup()
    {
        using var data = new TempDirectory();
        var open = new DirectoryInfo(data.Path).GetAccessControl();
        open.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(data.Path).SetAccessControl(open);

        await using var service = await ServiceTestHost.StartAsync($"{ServiceSettings.SectionName}:{nameof(ServiceSettings.DataDirectory)}={data.Path}");

        AssertLockedDown(data.Path);
    }

    [Fact]
    public async Task An_entropy_file_others_could_read_before_first_start_is_replaced()
    {
        using var data = new TempDirectory();
        var planted = new byte[32];
        Array.Fill(planted, (byte)7);
        var entropy = Path.Combine(data.Path, "keystore.entropy");
        File.WriteAllBytes(entropy, planted);
        GrantEveryone(new FileInfo(entropy));

        await using var service = await ServiceTestHost.StartAsync($"{ServiceSettings.SectionName}:{nameof(ServiceSettings.DataDirectory)}={data.Path}");
        using var repository = new TempDirectory();
        await service.RegisterRepositoryAsync(repository.Path, "main", "pw");

        Assert.NotEqual(planted, File.ReadAllBytes(entropy));
        AssertOnlyAllowedAccounts(new FileInfo(entropy).GetAccessControl());
    }

    [Fact]
    public async Task A_state_database_others_could_write_before_first_start_is_not_used()
    {
        using var data = new TempDirectory();
        var database = Path.Combine(data.Path, "state.db");
        File.WriteAllText(database, "planted by a standard user");
        GrantEveryone(new FileInfo(database));

        await using var service = await ServiceTestHost.StartAsync($"{ServiceSettings.SectionName}:{nameof(ServiceSettings.DataDirectory)}={data.Path}");

        Assert.Empty((await service.RepositoriesClient().ListAsync(new Contracts.ListRepositoriesRequest(), cancellationToken: TestContext.Current.CancellationToken)).Repositories);
        AssertOnlyAllowedAccounts(new FileInfo(database).GetAccessControl());
    }

    [Fact]
    public async Task A_shadow_copy_marker_others_could_write_is_removed_at_startup()
    {
        using var data = new TempDirectory();
        var markers = Directory.CreateDirectory(Path.Combine(data.Path, "Vss.Net", Contracts.ServiceEndpoint.ServiceName));
        var marker = Path.Combine(markers.FullName, $"{Guid.NewGuid():D}.vssset");
        File.WriteAllBytes(marker, []);
        GrantEveryone(new FileInfo(marker));

        await using var service = await ServiceTestHost.StartAsync(
            $"{ServiceSettings.SectionName}:{nameof(ServiceSettings.VssStateDirectory)}={Path.Combine(data.Path, "Vss.Net")}");

        Assert.False(File.Exists(marker), "A marker a standard user could have written must never be acted on.");
    }

    [Fact]
    public async Task State_the_service_wrote_itself_survives_a_restart()
    {
        await using var service = await ServiceTestHost.StartAsync();
        using var repository = new TempDirectory();
        await service.RegisterRepositoryAsync(repository.Path, "main", "pw");
        var entropy = File.ReadAllBytes(Path.Combine(service.DataDirectory, "keystore.entropy"));

        await service.RestartAsync();

        Assert.Equal(entropy, File.ReadAllBytes(Path.Combine(service.DataDirectory, "keystore.entropy")));
        Assert.Single((await service.RepositoriesClient().ListAsync(new Contracts.ListRepositoriesRequest(), cancellationToken: TestContext.Current.CancellationToken)).Repositories);
    }

    private static void GrantEveryone(FileInfo file)
    {
        var security = file.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(security);
    }

    private static void AssertOnlyAllowedAccounts(FileSystemSecurity security)
    {
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        Assert.All(rules, rule => Assert.Contains(rule.IdentityReference, AllowedAccounts()));
    }

    private static void AssertLockedDown(string folder)
    {
        var security = new DirectoryInfo(folder).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected, "The folder must not inherit the parent's (user-writable) ACL.");
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.All(rules, rule => Assert.Equal(AccessControlType.Allow, rule.AccessControlType));
        Assert.Equal(AllowedAccounts().OrderBy(sid => sid.Value), rules.Select(rule => rule.IdentityReference).Distinct().Cast<SecurityIdentifier>().OrderBy(sid => sid.Value));
    }

    /// <summary>The service account (this test process; SYSTEM when installed), SYSTEM and Administrators.</summary>
    private static HashSet<IdentityReference> AllowedAccounts()
    {
        using var current = WindowsIdentity.GetCurrent();
        return [current.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)];
    }
}
