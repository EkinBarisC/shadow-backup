namespace ShadowBackup.App.Shell;

/// <summary>The tray icon and its menu (the tray ticket fills it in): what the tray shows about the service.</summary>
public interface ITrayShell
{
    /// <summary>Shows <paramref name="toolTip"/> on the tray icon, and whether a run is in progress.</summary>
    void Update(string toolTip, bool runInProgress);
}

/// <summary>File and folder pickers, owned by the app's window.</summary>
public interface IPickers
{
    /// <summary>A folder the user picks; <see langword="null"/> when they cancel.</summary>
    Task<string?> PickFolderAsync();

    /// <summary>A file the user picks; <see langword="null"/> when they cancel.</summary>
    Task<string?> PickFileAsync();
}

/// <summary>The clipboard.</summary>
public interface IClipboard
{
    void SetText(string text);
}

/// <summary>Opens a file with the app Windows associates with it.</summary>
public interface ILauncher
{
    void OpenWithDefaultApp(string path);
}
