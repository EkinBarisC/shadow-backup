using System.Security.Principal;

namespace ShadowBackup.Testing;

/// <summary>
/// Tests that need administrator rights (VSS, SeBackup/SeRestore, creating shares, S4U) run in the elevated CI leg and
/// skip dynamically elsewhere; tests of what a standard user sees skip when elevated.
/// </summary>
internal static class Elevation
{
    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static void SkipUnlessElevated() =>
        Assert.SkipUnless(IsElevated, "Needs an elevated (administrator) process.");

    public static void SkipWhenElevated() =>
        Assert.SkipWhen(IsElevated, "Checks what a standard user sees; this process is elevated.");
}
