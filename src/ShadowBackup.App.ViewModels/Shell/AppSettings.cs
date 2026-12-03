using System.Text.Json;

namespace ShadowBackup.App.Shell;

/// <summary>The app's per-user settings, stored as JSON in <see cref="AppDataFolder.SettingsFile"/>.</summary>
public sealed record AppSettings
{
    /// <summary>The UI language ("en-US", "tr-TR"); <see langword="null"/> follows the system.</summary>
    public string? Language { get; init; }
}

/// <summary>Where the app keeps its per-user settings.</summary>
public interface IAppSettingsStore
{
    /// <summary>The saved settings; the defaults when none were saved or the file cannot be read.</summary>
    AppSettings Load();

    void Save(AppSettings settings);
}

/// <summary>The app's per-user folder: <c>%LocalAppData%\ShadowBackup</c>, with its settings and logs.</summary>
public static class AppDataFolder
{
    public static string Root { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShadowBackup");

    public static string SettingsFile { get; } = Path.Combine(Root, "settings.json");

    /// <summary>The app's rolling log files.</summary>
    public static string LogsDirectory { get; } = Path.Combine(Root, "logs");
}

/// <summary><see cref="IAppSettingsStore"/> on a JSON file.</summary>
public sealed class JsonAppSettingsStore(string path) : IAppSettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public AppSettings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Missing or damaged: start from the defaults, as on first run; the next save writes a good file.
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Options));
        File.Move(temporary, path, overwrite: true);
    }
}
