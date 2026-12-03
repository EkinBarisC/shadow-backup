using Microsoft.Win32;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// "Start at sign-in": the per-user Run entry (<c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>) that starts
/// this exe in the tray (<see cref="AppLaunch.TrayArgument"/>).
/// </summary>
internal sealed class StartAtSignIn : IStartAtSignIn
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ShadowBackup";

    private static string Command => $"\"{Environment.ProcessPath}\" {AppLaunch.TrayArgument}";

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string command && command.Length > 0;
        }

        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value)
            {
                key.SetValue(ValueName, Command, RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
    }
}
