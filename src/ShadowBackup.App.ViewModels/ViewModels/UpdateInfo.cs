using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>What Home, Settings and the tray read from the service's update status.</summary>
internal static class UpdateInfo
{
    /// <summary>The newer release on offer; <see langword="null"/> when none is (or checking is off).</summary>
    public static AvailableRelease? Available(UpdateStatus? status) =>
        status is { Enabled: true, Available: { Version.Length: > 0 } available } ? available : null;

    /// <summary>
    /// The newer release on offer as Home and Settings show it: "Version X.Y.Z is available" and its release notes;
    /// <see langword="null"/> when none is (or checking is off).
    /// </summary>
    public static OfferedUpdate? Offer(UpdateStatus? status, IStrings strings) =>
        Available(status) is { } release
            ? new OfferedUpdate(strings.Format("Update_Available", release.Version), ReleaseNotes(release))
            : null;

    /// <summary>The release's page with its release notes, when it is an https address.</summary>
    private static Uri? ReleaseNotes(AvailableRelease release) =>
        Uri.TryCreate(release.ReleaseNotesUrl, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps ? url : null;
}

/// <summary>A newer release on offer, as the app shows it.</summary>
/// <param name="Text">"Version X.Y.Z is available".</param>
/// <param name="ReleaseNotesUrl">Its page with its release notes; <see langword="null"/> when it has none to open.</param>
internal sealed record OfferedUpdate(string Text, Uri? ReleaseNotesUrl);
