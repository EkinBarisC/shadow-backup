using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace ShadowBackup.Testing;

/// <summary>
/// Reaches test folders over SMB through a loopback share, for the SMB backend tests. The admin share
/// (<c>\\localhost\C$</c>) is used where it is reachable; otherwise an elevated process creates a temporary share over the
/// test temp root (the elevated CI leg), removed when the process exits. With neither, the tests are skipped.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class LoopbackShare
{
    private static readonly Lazy<(string? UncRoot, string Reason)> Share = new(Find);

    /// <summary>The root every <see cref="TempDirectory"/> lives under.</summary>
    public static string TempRoot { get; } = Path.Combine(Path.GetTempPath(), "shadow-backup-tests");

    /// <summary>Why <see cref="UncPathOf"/> returns null.</summary>
    public static string SkipReason => Share.Value.Reason;

    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>
    /// The UNC path of <paramref name="localPath"/> (under <see cref="TempRoot"/>) through the loopback share,
    /// or null when no loopback share is available.
    /// </summary>
    public static string? UncPathOf(string localPath)
    {
        if (Share.Value.UncRoot is not { } root)
        {
            return null;
        }

        var relative = Path.GetRelativePath(TempRoot, Path.GetFullPath(localPath));
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? throw new ArgumentException($"'{localPath}' is not under {TempRoot}.", nameof(localPath))
            : Path.Join(root, relative);
    }

    /// <summary>
    /// A loopback address of its own for a test that connects a share with a test account's credentials. Windows lets a
    /// logon session reach one server with one set of credentials only (error 1219), and every test process runs in
    /// the same logon session: tests that would otherwise share <c>127.0.0.1</c> each reach the PC by another name.
    /// Not <c>localhost</c> (the shared loopback share, as the current account), nor 127.0.0.2 and up: the SMB client
    /// reaches the PC on 127.0.0.1 alone.
    /// </summary>
    public static class Servers
    {
        public const string AppRepositories = "127.0.0.1";
        public const string AppSetupWizard = "0--1.ipv6-literal.net";
        public static string ServiceRegistration => Environment.MachineName;
    }

    /// <summary>Shares <paramref name="localPath"/> as <paramref name="name"/> (elevated only); returns false when it cannot.</summary>
    public static bool TryCreateShare(string name, string localPath) =>
        IsElevated && Net("share", $"{name}={localPath}", "/GRANT:Everyone,FULL") && Directory.Exists($@"\\localhost\{name}\");

    public static void DeleteShare(string name) => Net("share", name, "/DELETE", "/Y");

    /// <summary>
    /// Ends this PC's SMB server sessions of <paramref name="userName"/> (elevated only). A client keeps a session after
    /// its connections are gone and reuses it with no new sign-in; with the session ended, the next connection signs in.
    /// </summary>
    public static void CloseSessionsOf(string userName)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "-NoProfile", "-NonInteractive", "-Command",
            $"Get-SmbSession | Where-Object {{ $_.ClientUserName -like '*\\{userName}' }} | Close-SmbSession -Force",
        })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        _ = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd();
        process.WaitForExit();
    }

    private static (string?, string) Find()
    {
        Directory.CreateDirectory(TempRoot);
        var adminShare = $@"\\localhost\{TempRoot[0]}$\{TempRoot[3..]}";
        if (Directory.Exists(adminShare))
        {
            return (adminShare, string.Empty);
        }

        var name = $"sb-tests-{Environment.ProcessId}";
        if (TryCreateShare(name, TempRoot))
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteShare(name);
            return ($@"\\localhost\{name}", string.Empty);
        }

        return (null, IsElevated
            ? $"No loopback SMB share: {adminShare} is not reachable and 'net share' failed."
            : $"No loopback SMB share: {adminShare} is not reachable, and creating a share needs elevation.");
    }

    private static bool Net(params string[] arguments)
    {
        var start = new ProcessStartInfo("net.exe")
        {
            // Never the console's input: a question from net would wait on it for good.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        _ = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0;
    }
}
