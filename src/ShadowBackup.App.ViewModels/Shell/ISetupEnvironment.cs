namespace ShadowBackup.App.Shell;

/// <summary>A connected drive the setup wizard offers as a destination.</summary>
/// <param name="Root">Its root folder (<c>E:\</c>).</param>
/// <param name="Label">Its volume label; empty when it has none.</param>
/// <param name="IsRemovable">Whether it is a removable disk (a USB stick or disk), which comes and goes.</param>
/// <param name="IsSystem">Whether Windows runs from it (and so, usually, the user's files live on it).</param>
/// <param name="FreeBytes">Free space.</param>
/// <param name="TotalBytes">Size.</param>
public sealed record Volume(string Root, string Label, bool IsRemovable, bool IsSystem, long FreeBytes, long TotalBytes);

/// <summary>The drives connected now.</summary>
public interface IVolumes
{
    /// <summary>The fixed and removable drives that are ready; may touch each drive, so call it off the UI thread.</summary>
    IReadOnlyList<Volume> Connected();
}

/// <summary>One of the user's known folders (Documents, Desktop, Pictures...).</summary>
/// <param name="Path">Where it is.</param>
/// <param name="IsOneDrive">Whether OneDrive syncs it (its files may be kept only online).</param>
public sealed record KnownFolder(string Path, bool IsOneDrive);

/// <summary>The user's known folders, which the setup wizard suggests as sources.</summary>
public interface IKnownFolders
{
    /// <summary>Documents, Desktop, Pictures, Videos, Music, Downloads and similar, where Windows says they are (they may not exist).</summary>
    IReadOnlyList<KnownFolder> Suggested();
}
