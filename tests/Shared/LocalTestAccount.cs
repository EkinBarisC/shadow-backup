using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;

namespace ShadowBackup.Testing;

/// <summary>
/// A local standard user created for one test and deleted afterwards. It never logs on, so it has no profile and no
/// logon session: what a plan owner looks like to a scheduled run while they are logged off. Needs an elevated process.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LocalTestAccount : IDisposable
{
    private LocalTestAccount(string name, SecurityIdentifier sid, string password)
    {
        Name = name;
        Sid = sid;
        Password = password;
    }

    /// <summary>The account name (no domain), at most 20 characters.</summary>
    public string Name { get; }

    public SecurityIdentifier Sid { get; }

    /// <summary>The account's random password, for a test that connects as it (a share credential).</summary>
    public string Password { get; }

    /// <summary>Creates the account (member of Users only) with a random password kept only by this object.</summary>
    public static LocalTestAccount Create()
    {
        var name = $"sbtest{RandomNumberGenerator.GetHexString(8, lowercase: true)}";
        var password = $"Aa1!{RandomNumberGenerator.GetHexString(24)}";
        Net("user", name, password, "/add", "/comment:Shadow Backup test account (safe to delete)");
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier));
            return new LocalTestAccount(name, sid, password);
        }
        catch
        {
            Net("user", name, "/delete");
            throw;
        }
    }

    /// <summary>Disables the account (Windows then refuses to log it on).</summary>
    public void Disable() => Net("user", Name, "/active:no");

    public void Dispose() => Net("user", Name, "/delete");

    private static void Net(params string[] arguments)
    {
        var start = new ProcessStartInfo("net.exe")
        {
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

        // "net user" asks whether to keep a password longer than 14 characters and waits for an answer: it gets "Y"
        // here rather than the console's input, which a run from a console never answers.
        process.StandardInput.WriteLine("Y");
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"net {arguments[0]} {arguments[1]} failed ({process.ExitCode}): {error}");
        }
    }
}
