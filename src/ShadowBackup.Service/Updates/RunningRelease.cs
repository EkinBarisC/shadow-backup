using System.Reflection;
using System.Runtime.InteropServices;

using ShadowBackup.Service.Rpc;

namespace ShadowBackup.Service.Updates;

/// <summary>
/// What the update check compares releases with: the running service's version and the architecture whose MSI it needs.
/// Tests replace it to be another version or architecture.
/// </summary>
internal sealed record RunningRelease(SemanticVersion Version, ReleaseArchitecture Architecture)
{
    /// <summary>
    /// The name rule of a release's MSI, with <c>{version}</c> and <c>{architecture}</c> to fill in: Directory.Build.props'
    /// <c>ReleaseMsiName</c>, which the release workflow names its MSIs by too.
    /// </summary>
    private static readonly string MsiNameRule = typeof(RunningRelease).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == "ReleaseMsiName").Value!;

    /// <summary>This process: its product version and its architecture.</summary>
    public static RunningRelease Current { get; } = new(
        SemanticVersion.TryParse(ServiceInfoRpc.ProductVersion, out var version) ? version : new SemanticVersion(0, 0, 0, string.Empty),
        RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? ReleaseArchitecture.Arm64 : ReleaseArchitecture.X64);

    /// <summary>The release's MSI for this architecture, e.g. <c>ShadowBackup-1.2.0-x64.msi</c>.</summary>
    public string MsiName(SemanticVersion release) => MsiNameRule
        .Replace("{version}", release.ToString(), StringComparison.Ordinal)
        .Replace("{architecture}", Architecture.ToString().ToLowerInvariant(), StringComparison.Ordinal);
}

/// <summary>The architectures a release has an MSI for (named in lowercase in the MSI's name).</summary>
internal enum ReleaseArchitecture
{
    X64,
    Arm64,
}
