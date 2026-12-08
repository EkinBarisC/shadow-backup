using System.Runtime.InteropServices;

using ShadowBackup.Service.Rpc;

namespace ShadowBackup.Service.Updates;

/// <summary>
/// What the update check compares releases with: the running service's version and the architecture whose MSI it needs
/// ("x64" or "arm64", as the release's MSIs are named). Tests replace it to be another version or architecture.
/// </summary>
internal sealed record RunningRelease(SemanticVersion Version, string Architecture)
{
    /// <summary>This process: its product version and its architecture.</summary>
    public static RunningRelease Current { get; } = new(
        SemanticVersion.TryParse(ServiceInfoRpc.ProductVersion, out var version) ? version : new SemanticVersion(0, 0, 0, string.Empty),
        RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64");

    /// <summary>The release's MSI for this architecture: <c>ShadowBackup-&lt;version&gt;-&lt;architecture&gt;.msi</c>.</summary>
    public string MsiName(SemanticVersion release) => $"ShadowBackup-{release}-{Architecture}.msi";
}
