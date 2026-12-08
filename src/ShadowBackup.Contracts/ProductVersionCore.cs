using System.Reflection;

namespace ShadowBackup.Contracts;

/// <summary>The product version a Shadow Backup program reports (the service, the app).</summary>
public static class ProductVersionCore
{
    /// <summary>
    /// The SemVer core of <paramref name="assembly"/>'s informational version: a CI build's pre-release suffix
    /// ("-ci.42") and the commit ("+sha") are not part of it; "0.0.0" when it has none.
    /// </summary>
    public static string Of(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var end = informational.IndexOfAny(['-', '+']);
        return end < 0 ? informational : informational[..end];
    }
}
