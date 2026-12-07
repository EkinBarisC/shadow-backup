using System.Diagnostics;
using System.Reflection;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The tests that launch the built app: one at a time, since every launch in a session hands over to the first.</summary>
[CollectionDefinition(BuiltApp.Collection, DisableParallelization = true)]
public sealed class OneBuiltAppAtATime;

/// <summary>The built app (ShadowBackup.exe), launched for real as a separate process.</summary>
internal static class BuiltApp
{
    /// <summary>The collection of the tests that launch the built app.</summary>
    public const string Collection = "The built app";

    public static TimeSpan Patience { get; } = TimeSpan.FromSeconds(20);

    /// <summary>The built app, or <see langword="null"/> when it is not built.</summary>
    public static string? Executable()
    {
        var directory = typeof(BuiltApp).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "AppOutputDirectory").Value!;
        return Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "ShadowBackup.exe", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
    }

    /// <summary>The built app, skipping the calling test when it is not built.</summary>
    public static string RequireExecutable()
    {
        var exe = Executable();
        Assert.SkipWhen(exe is null, "The app is not built; build the solution (the App project) first.");
        return exe!;
    }

    /// <summary>
    /// Skips the calling test when another Shadow Backup app runs in this session (a developer's own tray app): a launch
    /// would hand over to it rather than start.
    /// </summary>
    public static void SkipWhenAnotherRunsInThisSession()
    {
        var session = Process.GetCurrentProcess().SessionId;
        var others = Process.GetProcessesByName("ShadowBackup").Count(process => process.SessionId == session);
        Assert.SkipWhen(others > 0, "Another Shadow Backup app runs in this session: a launch would hand over to it.");
    }

    /// <summary>Starts the app, on a service pipe nobody listens on (it does not touch the installed service).</summary>
    public static Process Launch(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["SHADOW_BACKUP_PIPE"] = $"ShadowBackup.Tests.{Guid.NewGuid():N}";
        return Process.Start(start) ?? throw new InvalidOperationException("The app did not start.");
    }

    /// <summary>Whether <paramref name="process"/> has loaded the native module <paramref name="module"/>.</summary>
    public static bool HasLoaded(Process process, string module)
    {
        try
        {
            process.Refresh();
            return process.Modules.Cast<ProcessModule>().Any(loaded => string.Equals(loaded.ModuleName, module, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // The process is still starting (its module list is not readable yet).
            return false;
        }
    }

    /// <summary>Whether <paramref name="process"/> ended within the patience; it is killed otherwise.</summary>
    public static async Task<bool> WaitForExitAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(Patience);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            return false;
        }
    }

    public static async Task<bool> UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        return true;
    }
}
