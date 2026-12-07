using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests;

public sealed class AppSettingsStoreTests
{
    [Fact]
    public void Settings_saved_by_one_run_of_the_app_are_loaded_by_the_next()
    {
        using var folder = new TempDirectory();
        var path = folder.Combine("ShadowBackup", "settings.json");

        new JsonAppSettingsStore(path).Save(new AppSettings { Language = "tr-TR" });

        Assert.Equal("tr-TR", new JsonAppSettingsStore(path).Load().Language);
    }

    [Fact]
    public void A_missing_or_damaged_settings_file_gives_the_defaults()
    {
        using var folder = new TempDirectory();
        var path = folder.Combine("settings.json");

        Assert.Equal(new AppSettings(), new JsonAppSettingsStore(path).Load());

        File.WriteAllText(path, "{ not json");
        Assert.Equal(new AppSettings(), new JsonAppSettingsStore(path).Load());
    }

    [Fact]
    public void The_app_keeps_its_settings_and_logs_under_LocalAppData()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.Equal(Path.Combine(localAppData, "ShadowBackup", "settings.json"), AppDataFolder.SettingsFile);
        Assert.Equal(Path.Combine(localAppData, "ShadowBackup", "logs"), AppDataFolder.LogsDirectory);
    }
}
