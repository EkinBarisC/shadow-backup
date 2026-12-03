namespace ShadowBackup.App.Shell;

/// <summary>A "save as" picker, owned by the app's window.</summary>
public interface ISaveFilePicker
{
    /// <summary>Where the user chooses to save a file, starting from <paramref name="suggestedFileName"/>; <see langword="null"/> when they cancel.</summary>
    Task<string?> PickSaveFileAsync(string suggestedFileName);
}

/// <summary>Where the app writes its own rolling log files (<see cref="AppDataFolder.LogsDirectory"/> in the app).</summary>
/// <param name="Directory">The folder holding the app's <c>*.log</c> files.</param>
public sealed record AppLogs(string Directory);
