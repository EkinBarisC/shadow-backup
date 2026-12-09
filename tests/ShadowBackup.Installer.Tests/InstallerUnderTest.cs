using System.Diagnostics;
using System.Text;

namespace ShadowBackup.Installer.Tests;

/// <summary>Every installer test installs or uninstalls the one product on this machine: never two at once.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class OneProductAtATime
{
    public const string Name = "The machine's Shadow Backup";
}

/// <summary>
/// The MSI under test and <c>msiexec</c> around it. The tests run only when <see cref="MsiVariable"/> names an MSI (CI's
/// installer step sets it to the MSI it just built), since they install and uninstall Shadow Backup on this machine.
/// </summary>
internal static class InstallerUnderTest
{
    /// <summary>The MSI to test. Unset, every installer test skips.</summary>
    public const string MsiVariable = "SHADOWBACKUP_INSTALLER_TESTS_MSI";

    /// <summary>
    /// An older MSI of the same product (built from the same source with a lower version), for the upgrade tests. Unset,
    /// they skip.
    /// </summary>
    public const string OlderMsiVariable = "SHADOWBACKUP_INSTALLER_TESTS_OLDER_MSI";

    /// <summary>Where the verbose <c>msiexec</c> logs go (CI uploads them on failure). Default: a folder under temp.</summary>
    public const string LogsVariable = "SHADOWBACKUP_INSTALLER_TESTS_LOGS";

    public const string NotOptedIn =
        $"Installs Shadow Backup on this machine: runs only when {MsiVariable} names the MSI to test (CI's installer step).";

    /// <summary>The MSI's full path, or null when the tests are not opted in.</summary>
    public static string? Msi { get; } = Environment.GetEnvironmentVariable(MsiVariable) is { Length: > 0 } msi ? Path.GetFullPath(msi) : null;

    private static string Logs { get; } = Environment.GetEnvironmentVariable(LogsVariable) is { Length: > 0 } logs
        ? logs
        : Path.Join(Path.GetTempPath(), "shadow-backup-installer-logs");

    /// <summary>Skips the calling test unless it is opted in and elevated (msiexec /qn cannot ask for elevation).</summary>
    public static string RequireMsi()
    {
        Assert.SkipWhen(Msi is null, NotOptedIn);
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        Assert.True(File.Exists(Msi), $"{MsiVariable} names {Msi}, which does not exist.");
        return Msi!;
    }

    /// <summary>The older MSI's full path, or null when there is none.</summary>
    public static string? OlderMsi { get; } = Environment.GetEnvironmentVariable(OlderMsiVariable) is { Length: > 0 } older ? Path.GetFullPath(older) : null;

    /// <summary>
    /// The MSI under test and the older one, skipping the calling test unless both are given and it is elevated.
    /// </summary>
    public static (string Newer, string Older) RequireOlderMsi()
    {
        var newer = RequireMsi();
        Assert.SkipWhen(OlderMsi is null, $"Upgrades Shadow Backup on this machine: runs only when {OlderMsiVariable} names an older MSI (CI's installer step).");
        Assert.True(File.Exists(OlderMsi), $"{OlderMsiVariable} names {OlderMsi}, which does not exist.");
        return (newer, OlderMsi!);
    }

    /// <summary>Whether the tests can change this machine (opted in and elevated): fixtures act only then.</summary>
    public static bool CanRun => Msi is not null && Elevation.IsElevated;

    /// <summary>Installs <paramref name="msi"/> silently, as <c>msiexec /i … /qn</c> from a script would.</summary>
    public static MsiexecResult Install(string msi, params string[] properties) => Run("install", ["/i", msi, .. properties]);

    /// <summary>Uninstalls the product of <paramref name="msi"/> silently.</summary>
    public static MsiexecResult Uninstall(string msi) => Run("uninstall", ["/x", msi]);

    /// <summary>
    /// Uninstalls whichever of <paramref name="msis"/>' products is installed (a test's cleanup, wherever it stopped).
    /// </summary>
    public static void UninstallAny(params string[] msis)
    {
        const int UnknownProduct = 1605;
        foreach (var uninstall in msis.Select(Uninstall))
        {
            Assert.True(uninstall.Succeeded || uninstall.ExitCode == UnknownProduct, uninstall.Describe());
        }
    }

    /// <summary>
    /// Repairs the product of <paramref name="msi"/> silently, as Settings &gt; Apps' "Repair" does: missing or older
    /// files and the machine and user registration are put back (<c>REINSTALLMODE=omus</c>).
    /// </summary>
    public static MsiexecResult Repair(string msi) => Run("repair", ["/fomus", msi]);

    private static MsiexecResult Run(string what, string[] arguments)
    {
        Directory.CreateDirectory(Logs);
        var log = Path.Join(Logs, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{what}.log");
        var start = new ProcessStartInfo("msiexec.exe") { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        string[] logging = ["/qn", "/norestart", "/l*v", log];
        foreach (var argument in logging)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        if (!process.WaitForExit(TimeSpan.FromMinutes(15)))
        {
            process.Kill();
            throw new TimeoutException($"msiexec {what} did not finish in 15 minutes (log: {log}).");
        }

        return new MsiexecResult(what, process.ExitCode, log);
    }
}

/// <summary>What <c>msiexec</c> returned, with its verbose log.</summary>
internal sealed record MsiexecResult(string What, int ExitCode, string LogPath)
{
    /// <summary>Success, or success that needs a restart to finish (never expected here, but not a failure).</summary>
    public bool Succeeded => ExitCode is 0 or 3010;

    public string Log => File.Exists(LogPath) ? ReadLog() : string.Empty;

    /// <summary>Fails the test unless msiexec succeeded, quoting the log around the failure.</summary>
    public void AssertSucceeded() => Assert.True(Succeeded, Describe());

    /// <summary>The exit code and the log lines that explain a failure (the error messages and the failing action).</summary>
    public string Describe()
    {
        var lines = Log.Split('\n');
        var failure = Array.FindIndex(lines, line => line.Contains("Return value 3.", StringComparison.Ordinal));
        var excerpt = failure >= 0
            ? lines[Math.Max(0, failure - 40)..(failure + 1)]
            : lines.Where(line => line.Contains("Error ", StringComparison.Ordinal) || line.Contains("error", StringComparison.Ordinal)).Take(40).ToArray();
        return $"msiexec {What} exited with {ExitCode} (log: {LogPath}){Environment.NewLine}{string.Join('\n', excerpt)}";
    }

    // msiexec writes its verbose log as UTF-16 when the log is created by /l*v.
    private string ReadLog()
    {
        using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.Unicode, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
