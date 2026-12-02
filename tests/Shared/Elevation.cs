using System.Runtime.Versioning;
using System.Security.Principal;

namespace ShadowBackup.Testing;

/// <summary>
/// Whether the test process runs elevated. Tests that need administrator rights (VSS, SMB shares, backup and
/// restore privileges, S4U) skip themselves dynamically: <c>Assert.SkipUnless(Elevation.IsElevated, Elevation.Required)</c>.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Elevation
{
    public const string Required = "Needs an elevated (administrator) process; it runs in the elevated CI leg.";

    public const string MustNotBe = "Checks the behaviour for a standard user; it runs in the non-elevated CI leg.";

    public static bool IsElevated { get; } =
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
}
