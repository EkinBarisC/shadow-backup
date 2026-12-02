namespace ShadowBackup.Windows.Tests;

/// <summary><see cref="ProcessPrivileges"/>: enabling a privilege reports whether the process token holds it.</summary>
public sealed class ProcessPrivilegesTests
{
    [Fact]
    public void A_privilege_every_account_holds_is_enabled()
    {
        Assert.True(ProcessPrivileges.TryEnable("SeChangeNotifyPrivilege"));
    }

    [Fact]
    public void A_privilege_the_account_does_not_hold_stays_off()
    {
        // Only LocalSystem holds the "act as part of the operating system" privilege, never a test account.
        Assert.False(ProcessPrivileges.TryEnable("SeTcbPrivilege"));
    }

    [Fact]
    public void A_standard_user_cannot_enable_the_backup_privilege()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);

        Assert.False(ProcessPrivileges.TryEnableBackupPrivilege());
    }
}
