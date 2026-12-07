using Microsoft.Win32;

using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Updates;

/// <summary>
/// The MSI's install-time choices (ADR 0017), which it cannot write into the state database itself: a first install with
/// <c>UPDATECHECK=0</c> leaves the value <c>UpdateCheck = 0</c> under <see cref="ServiceSettings.InstallerOptionsKey"/>.
/// The service applies it at its next start (the end of that install) by turning the update check off, and deletes it,
/// so it is applied once: an administrator who turns checking on later keeps their choice, and an upgrade (which never
/// writes the value) keeps whatever the PC had.
/// </summary>
internal static partial class InstallerOptions
{
    public const string UpdateCheckValue = "UpdateCheck";

    /// <summary>Applies and deletes what the installer left; nothing when it left nothing.</summary>
    public static void Apply(IServiceProvider services)
    {
        var settings = services.GetRequiredService<ServiceSettings>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(InstallerOptions).FullName!);
        using var key = Open(settings.InstallerOptionsKey);
        if (key?.GetValue(UpdateCheckValue) is not int updateCheck)
        {
            return;
        }

        if (updateCheck == 0)
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<StateDbContext>();
            var setting = db.Settings.Find(SettingRecord.UpdateCheckEnabled);
            if (setting is null)
            {
                db.Settings.Add(new SettingRecord { Key = SettingRecord.UpdateCheckEnabled, Value = "false" });
            }
            else
            {
                setting.Value = "false";
            }

            db.SaveChanges();
            LogUpdateCheckTurnedOff(logger);
        }

        key.DeleteValue(UpdateCheckValue, throwOnMissingValue: false);
    }

    /// <summary>The key <paramref name="name"/> ("HKEY_LOCAL_MACHINE\…"), writable; <see langword="null"/> when it does not exist.</summary>
    private static RegistryKey? Open(string name)
    {
        var separator = name.IndexOf('\\', StringComparison.Ordinal);
        if (separator < 0)
        {
            return null;
        }

        var root = name[..separator].ToUpperInvariant() switch
        {
            "HKEY_LOCAL_MACHINE" or "HKLM" => Registry.LocalMachine,
            "HKEY_CURRENT_USER" or "HKCU" => Registry.CurrentUser,
            _ => null,
        };
        return root?.OpenSubKey(name[(separator + 1)..], writable: true);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The update check was turned off, as the installer was told (UPDATECHECK=0)")]
    private static partial void LogUpdateCheckTurnedOff(ILogger logger);
}
