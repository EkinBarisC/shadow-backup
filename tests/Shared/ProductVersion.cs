namespace ShadowBackup.Testing;

/// <summary>
/// The SemVer core this build was stamped with (VersionPrefix, or the tag's version in a release build), read from the
/// test assembly's own AssemblyVersion: the version the service and the app must report, whatever pre-release suffix
/// (a CI build's "-ci.42") the build carried. Update tests offer <see cref="Next"/> and <see cref="AfterNext"/>, so they
/// hold whatever version the build has (a release build of v1.0.0 runs as 1.0.0, not as VersionPrefix's 0.1.0).
/// </summary>
internal static class ProductVersion
{
    private static readonly Version Built = typeof(ProductVersion).Assembly.GetName().Version!;

    public static string Core { get; } = Built.ToString(3);

    /// <summary>A release newer than this build: its next minor version.</summary>
    public static string Next { get; } = $"{Built.Major}.{Built.Minor + 1}.0";

    /// <summary>A release newer than <see cref="Next"/>.</summary>
    public static string AfterNext { get; } = $"{Built.Major}.{Built.Minor + 2}.0";
}
