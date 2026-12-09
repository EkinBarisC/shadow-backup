namespace ShadowBackup.Testing;

/// <summary>
/// The SemVer core this build was stamped with (VersionPrefix, or the tag's version in a release build), read from the
/// test assembly's own AssemblyVersion: the version the service and the app must report, whatever pre-release suffix
/// (a CI build's "-ci.42") the build carried.
/// </summary>
internal static class ProductVersion
{
    public static string Core { get; } = typeof(ProductVersion).Assembly.GetName().Version!.ToString(3);
}
