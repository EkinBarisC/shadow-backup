using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// How far a run is, from 0 to 1, the one rule Home, the update dialog and the Restore screen share; <see langword="null"/>
/// while it is not known.
/// </summary>
internal static class RunPercent
{
    /// <summary>A backup once its sources are counted: bytes read or reused of those they hold (all done when they hold none).</summary>
    public static double? Of(BackupProgress backup) => !backup.CountingFinished ? null
        : backup.TotalBytes <= 0 ? 1
        : Math.Clamp((double)(backup.BytesRead + backup.BytesReused) / backup.TotalBytes, 0, 1);

    /// <summary>A restore, which knows its total from the start: bytes written of those it writes.</summary>
    public static double? Of(RestoreProgress restore) =>
        restore.BytesTotal > 0 ? Math.Clamp((double)restore.BytesDone / restore.BytesTotal, 0, 1) : null;
}
