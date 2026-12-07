using System.Text.Json;

namespace ShadowBackup.App.Shell;

/// <summary>The app's per-user settings, stored as JSON in <see cref="AppDataFolder.SettingsFile"/>.</summary>
public sealed record AppSettings
{
    /// <summary>The UI language ("en-US", "tr-TR"); <see langword="null"/> follows the system.</summary>
    public string? Language { get; init; }

    /// <summary>Which toasts the user wants.</summary>
    public NotificationPreferences Notifications { get; init; } = new();

    /// <summary>
    /// What the tray's "Pause all plans" paused, and when it resumes them; <see langword="null"/> when nothing is paused
    /// that way. Kept here so plans resume even after the app restarted.
    /// </summary>
    public PauseAll? PausedAll { get; init; }

    /// <summary>
    /// Whether the app already added its sign-in entry on its first run. It does so once: a user who turns "start at
    /// sign-in" off keeps it off.
    /// </summary>
    public bool SignInEntryAdded { get; init; }

    /// <summary>The local day each plan's stale-protection reminder was last shown, by plan ID (at most one a day).</summary>
    public IReadOnlyDictionary<string, DateOnly> StaleRemindersShown { get; init; } = NoReminders;

    /// <summary>The newest version an "update available" toast was shown for (one toast per version); <see langword="null"/> for none.</summary>
    public string? UpdateToastShownFor { get; init; }

    // One shared empty value, so default settings compare equal.
    private static readonly IReadOnlyDictionary<string, DateOnly> NoReminders = new Dictionary<string, DateOnly>();
}

/// <summary>Which toasts the user wants. By default: problems, reminders, the backup drive and new versions, but no routine successes.</summary>
public sealed record NotificationPreferences
{
    /// <summary>A run failed, completed with warnings or was interrupted.</summary>
    public bool RunProblems { get; init; } = true;

    /// <summary>A run succeeded (routine; off by default).</summary>
    public bool RunSucceeded { get; init; }

    /// <summary>A plan went <see cref="StaleProtectionDays"/> days without a successful backup.</summary>
    public bool StaleProtection { get; init; } = true;

    /// <summary>How many days without a successful backup make a plan's reminder.</summary>
    public int StaleProtectionDays { get; init; } = 7;

    /// <summary>A backup started because its drive was connected, and the drive is safe to unplug after it.</summary>
    public bool DriveBackups { get; init; } = true;

    /// <summary>A newer version of Shadow Backup is available (one toast per version).</summary>
    public bool UpdateAvailable { get; init; } = true;
}

/// <summary>The plans "Pause all plans" paused (by plan ID), and when they resume.</summary>
public sealed record PauseAll(IReadOnlyList<string> PlanIds, DateTimeOffset Until);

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
