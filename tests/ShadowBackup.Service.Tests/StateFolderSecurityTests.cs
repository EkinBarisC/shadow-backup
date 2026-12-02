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
