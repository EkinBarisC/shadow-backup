using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;

using Microsoft.Win32;

namespace ShadowBackup.Installer.Tests;

/// <summary>
/// What an installed Shadow Backup looks like to Windows, read the way Windows and a user see it: the service control
/// manager, the local group, the registry, the file system, Settings &gt; Apps and the installed CLI.
/// </summary>
internal static partial class InstalledProduct
{
    public const string ServiceName = "ShadowBackup";
    public const string GroupName = "Shadow Backup Users";
    public const string EventSource = "Shadow Backup";
    public const string DisplayName = "Shadow Backup";

    public static string InstallFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Shadow Backup");

    public static string ServiceExe { get; } = Path.Combine(InstallFolder, "Service", "ShadowBackup.Service.exe");

    public static string AppExe { get; } = Path.Combine(InstallFolder, "App", "ShadowBackup.exe");

    /// <summary>The app's license, beside it (Settings &gt; About opens it).</summary>
    public static string AppLicense { get; } = Path.Combine(InstallFolder, "App", "LICENSE.txt");

    /// <summary>The third-party notices, beside the app (Settings &gt; About opens them).</summary>
    public static string AppNotices { get; } = Path.Combine(InstallFolder, "App", "THIRD-PARTY-NOTICES.txt");

    public static string CliFolder { get; } = Path.Combine(InstallFolder, "CLI");

    public static string CliExe { get; } = Path.Combine(CliFolder, "shadow-backup.exe");

    public static string StartMenuShortcut { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Shadow Backup.lnk");

    /// <summary>The service's state folder (database, keys, logs): never removed by an uninstall.</summary>
    public static string StateFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ShadowBackup");

    public static SecurityIdentifier CurrentUser { get; } = WindowsIdentity.GetCurrent().User!;

    public static bool ServiceExists => ServiceController.GetServices().Any(service => service.ServiceName == ServiceName);

    /// <summary>The service's registration as the service control manager keeps it.</summary>
    public static RegistryKey? ServiceKey() => Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}");

    /// <summary>
    /// The service's recovery actions (SERVICE_FAILURE_ACTIONS as the SCM stores it: reset period, two unused pointers,
    /// the action count, a pointer, then a type and a delay per action).
    /// </summary>
    public static (TimeSpan ResetPeriod, (int Type, TimeSpan Delay)[] Actions)? FailureActions()
    {
        using var key = ServiceKey();
        if (key?.GetValue("FailureActions") is not byte[] data || data.Length < 20)
        {
            return null;
        }

        var reset = TimeSpan.FromSeconds(BitConverter.ToUInt32(data, 0));
        var count = BitConverter.ToInt32(data, 12);
        var actions = Enumerable.Range(0, count)
            .Select(i => (BitConverter.ToInt32(data, 20 + (i * 8)), TimeSpan.FromMilliseconds(BitConverter.ToUInt32(data, 24 + (i * 8)))))
            .ToArray();
        return (reset, actions);
    }

    /// <summary>
    /// The machine-wide Run value that starts the app at every user's sign-in (the app turns it off per user through
    /// StartupApproved, by the same name); null when there is none.
    /// </summary>
    public static string? MachineRunCommand()
    {
        using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
            .OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
        return key?.GetValue("ShadowBackup") as string;
    }

    /// <summary>
    /// The current user's sign-in choice for the machine-wide Run value: their StartupApproved value of the same name
    /// (what the app's Settings, or Task Manager's Startup page, writes); null when they never chose. Setting null removes it.
    /// </summary>
    public static byte[]? UserSignInChoice
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupApprovedKey);
            return key?.GetValue("ShadowBackup") as byte[];
        }

        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(StartupApprovedKey);
            if (value is null)
            {
                key.DeleteValue("ShadowBackup", throwOnMissingValue: false);
            }
            else
            {
                key.SetValue("ShadowBackup", value, RegistryValueKind.Binary);
            }
        }
    }

    private const string StartupApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    /// <summary>Runs <c>sc.exe</c> (the service control manager's own tool), failing the test if it fails.</summary>
    public static void Sc(params string[] arguments)
    {
        var start = new ProcessStartInfo("sc.exe") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"sc {string.Join(' ', arguments)} failed ({process.ExitCode}): {output}");
    }

    public static bool EventSourceExists()
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\EventLog\Application\{EventSource}");
        return key is not null;
    }

    /// <summary>The machine PATH's folders, without trailing separators.</summary>
    public static IReadOnlyList<string> MachinePath() =>
        [.. (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(folder => folder.TrimEnd('\\'))];

    /// <summary>
    /// The Settings &gt; Apps entries named Shadow Backup (per-machine, so under HKLM). Windows Installer writes no
    /// DisplayIcon value for an MSI: Settings shows the product's registered icon (ARPPRODUCTICON), read here through
    /// MsiGetProductInfo; it is null when the entry is not an MSI product or has no icon.
    /// </summary>
    public static IReadOnlyList<(string DisplayVersion, string Publisher, string? Icon, bool NoModify)> AppsEntries()
    {
        using var uninstall = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")!;
        var entries = new List<(string, string, string?, bool)>();
        foreach (var name in uninstall.GetSubKeyNames())
        {
            using var entry = uninstall.OpenSubKey(name);
            if (entry?.GetValue("DisplayName") as string == DisplayName)
            {
                entries.Add((
                    entry.GetValue("DisplayVersion") as string ?? string.Empty,
                    entry.GetValue("Publisher") as string ?? string.Empty,
                    ProductIcon(name),
                    entry.GetValue("NoModify") is int noModify && noModify == 1));
            }
        }

        return entries;
    }

    private static string? ProductIcon(string productCode)
    {
        var buffer = new char[1024];
        var length = buffer.Length;
        return MsiGetProductInfo(productCode, "ProductIcon", buffer, ref length) == 0 && length > 0
            ? new string(buffer, 0, length)
            : null;
    }

    /// <summary>The local group's members, or null when the group does not exist.</summary>
    public static IReadOnlyList<SecurityIdentifier>? GroupMembers()
    {
        const int GroupNotFound = 2220;
        const int NoSuchAlias = 1376;
        var status = NetLocalGroupGetMembers(null, GroupName, 0, out var buffer, -1, out var read, out _, IntPtr.Zero);
        try
        {
            if (status is GroupNotFound or NoSuchAlias)
            {
                return null;
            }

            Assert.Equal(0, status);
            return [.. Enumerable.Range(0, read).Select(i => new SecurityIdentifier(Marshal.ReadIntPtr(buffer, i * IntPtr.Size)))];
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                _ = NetApiBufferFree(buffer);
            }
        }
    }

    /// <summary>Waits until the installed service answers <c>service status</c> (it has just been started).</summary>
    public static async Task<CliResult> WaitForServiceAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TestPatience.ServiceAction;
        while (true)
        {
            var status = await Cli().RunAsync(cancellationToken, "service", "status");
            if (status.ExitCode == 0 || DateTime.UtcNow > deadline)
            {
                return status;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    /// <summary>The installed CLI, run as a separate process the way a user runs it.</summary>
    public static InstalledCli Cli() => new(CliExe);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetLocalGroupGetMembers(
        string? serverName, string groupName, int level, out IntPtr buffer, int preferredMaxLength, out int entriesRead, out int totalEntries, IntPtr resumeHandle);

    [LibraryImport("netapi32.dll")]
    private static partial int NetApiBufferFree(IntPtr buffer);

    [LibraryImport("msi.dll", EntryPoint = "MsiGetProductInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MsiGetProductInfo(string product, string property, [Out] char[] value, ref int valueLength);
}

/// <summary>An installed <c>shadow-backup.exe</c> with an environment of its own (a password, say).</summary>
internal sealed class InstalledCli(string exe)
{
    private readonly Dictionary<string, string> _environment = [];

    public InstalledCli WithPassword(string password)
    {
        _environment["SHADOW_BACKUP_PASSWORD"] = password;
        return this;
    }

    public async Task<CliResult> RunAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            // A console of its own: an upgrade's Restart Manager closes a CLI still running from the installed files
            // with Ctrl+C to its console, which must not reach the test run's.
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in _environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return new CliResult(process.ExitCode, await output, await error);
    }
}

internal sealed record CliResult(int ExitCode, string Output, string Error)
{
    public override string ToString() => $"exit {ExitCode}{Environment.NewLine}{Output}{Error}";
}
