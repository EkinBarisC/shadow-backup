using System.ComponentModel;
using System.Diagnostics;

namespace ShadowBackup.Locks;

/// <summary>
/// Who takes locks and the timing rules of docs/format.md §12. Tests replace parts of it to play other hosts,
/// dead processes or short refresh intervals.
/// </summary>
/// <param name="Host">This machine's name, written into every lock.</param>
/// <param name="Pid">This process's ID, written into every lock.</param>
/// <param name="Time">Clock for lock timestamps, staleness and waiting.</param>
/// <param name="IsProcessAlive">Whether a process with this ID runs on this host.</param>
internal sealed record LockEnvironment(string Host, int Pid, TimeProvider Time, Func<int, bool> IsProcessAlive)
{
    /// <summary>The current machine and process with the system clock.</summary>
    public static LockEnvironment Current { get; } = new(Environment.MachineName, Environment.ProcessId, TimeProvider.System, ProcessExists);

    /// <summary>How often a holder rewrites its lock (5 minutes).</summary>
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>A lock not refreshed for this long is stale (30 minutes).</summary>
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How often a waiting acquirer looks again.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Whether <paramref name="host"/> names this machine (case-insensitive, like Windows machine names).</summary>
    public bool IsThisHost(string host) => string.Equals(host, Host, StringComparison.OrdinalIgnoreCase);

    private static bool ProcessExists(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            // Exists but cannot be inspected (another user's or a system process): assume it is alive.
            return true;
        }
    }
}
