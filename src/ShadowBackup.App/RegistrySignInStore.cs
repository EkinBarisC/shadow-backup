using Microsoft.Win32;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// The sign-in entries in the registry. The MSI writes the machine-wide Run value
/// (<c>HKLM\Software\Microsoft\Windows\CurrentVersion\Run</c>, <see cref="ValueName"/>) starting the installed exe in the
/// tray (<see cref="AppLaunch.TrayArgument"/>) for every user. Each user turns it off or on for themselves with their own
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run</c> value of the same name, as Task
/// Manager's Startup page does: no elevation. A development build has the user's own Run value (M3's, and
/// <c>scripts\dev-setup.ps1</c>'s).
/// </summary>
internal sealed class RegistrySignInStore : ISignInStore
{
    /// <summary>The name of every Run and StartupApproved value of the app (the MSI's machine-wide one too).</summary>
    public const string ValueName = "ShadowBackup";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    private static string Exe => Environment.ProcessPath ?? throw new InvalidOperationException("The app's exe is unknown.");

    private static string Command => $"\"{Exe}\" {AppLaunch.TrayArgument}";

    public bool RunsInstalled
    {
        get
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string command && StartupApproval.Starts(command, Exe);
        }
    }

    public bool UserRunEntry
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

    public bool MachineEntryApproved
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupApprovedKey);
            return StartupApproval.IsApproved(key?.GetValue(ValueName) as byte[]);
        }

        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(StartupApprovedKey);
            key.SetValue(ValueName, StartupApproval.Value(value, DateTime.UtcNow), RegistryValueKind.Binary);
        }
    }
}

/// <summary>
/// A StartupApproved value: 12 bytes, the first one even when the entry is enabled (2, or 6) and odd when the user
/// disabled it (3, or 7), then the time it was disabled (a FILETIME) at offset 4.
/// </summary>
internal static class StartupApproval
{
    private const byte Enabled = 0x02;
    private const byte Disabled = 0x03;

    /// <summary>Whether <paramref name="value"/> lets the entry start; no value (the user never chose) does.</summary>
    public static bool IsApproved(byte[]? value) => value is not { Length: > 0 } || (value[0] & 1) == 0;

    /// <summary>The value that enables or disables the entry, disabled at <paramref name="nowUtc"/>.</summary>
    public static byte[] Value(bool approved, DateTime nowUtc)
    {
        var value = new byte[12];
        value[0] = approved ? Enabled : Disabled;
        if (!approved)
        {
            BitConverter.TryWriteBytes(value.AsSpan(4), nowUtc.ToFileTimeUtc());
        }

        return value;
    }

    /// <summary>Whether the Run <paramref name="command"/> starts <paramref name="exe"/> (its first, possibly quoted, token).</summary>
    public static bool Starts(string command, string exe)
    {
        var trimmed = command.Trim();
        var path = trimmed.StartsWith('"')
            ? trimmed[1..].Split('"', 2)[0]
            : trimmed.Split(' ', 2)[0];
        try
        {
            return string.Equals(Path.GetFullPath(path), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
