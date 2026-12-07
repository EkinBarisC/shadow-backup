using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>What Home, Settings and the tray read from the service's update status.</summary>
internal static class UpdateInfo
{
    /// <summary>The newer release on offer; <see langword="null"/> when none is (or checking is off).</summary>
    public static AvailableRelease? Available(UpdateStatus? status) =>
        status is { Enabled: true, Available: { Version.Length: > 0 } available } ? available : null;

    /// <summary>The release's page with its release notes, when it is a web address.</summary>
    public static Uri? ReleaseNotes(AvailableRelease? release) =>
        release is not null && Uri.TryCreate(release.ReleaseNotesUrl, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps ? url : null;
}
