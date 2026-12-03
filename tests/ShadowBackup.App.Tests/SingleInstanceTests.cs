using System.Diagnostics;
using System.Reflection;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests;

/// <summary>
/// One app instance per session: the built app, launched for real. The tray app starts hidden with <c>--tray</c>; a
/// second launch hands over to it (it shows its window) and exits. Also how a launch is read (tray or window-only).
/// </summary>
public sealed class SingleInstanceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task A_second_launch_activates_the_first_instance_and_exits()
    {
        var exe = AppExecutable();
        Assert.SkipWhen(exe is null, "The app is not built; build the solution (the App project) first.");

        using var first = Launch(exe!, AppLaunch.TrayArgument);
        try
        {
            // XAML loads only after Program.Main has registered the instance key, so from here on a second launch is
            // redirected to the first. The launch comes while the first is still starting up (before App.OnLaunched),
            // which must not lose it.
            Assert.True(await UntilAsync(() => HasLoaded(first, "Microsoft.ui.xaml.dll")), "The first instance did not start XAML.");
            first.Refresh();
            Assert.False(first.HasExited, "The first instance ended.");
            var windowAtStart = first.MainWindowHandle;

            using var second = Launch(exe!);
            var secondEnded = await WaitForExitAsync(second);
            var shown = await UntilAsync(() =>
            {
                first.Refresh();
                return first.MainWindowHandle != IntPtr.Zero;
            });

            Assert.True(secondEnded, "The second launch did not exit.");
            Assert.Equal(0, second.ExitCode);
            first.Refresh();
            Assert.False(first.HasExited, "The first instance ended.");
            Assert.True(shown, "The first instance did not show its window.");
            if (!Elevation.IsElevated)
            {
                Assert.Equal(IntPtr.Zero, windowAtStart);
            }
        }
        finally
        {
            first.Kill();
        }
    }

    [Fact]
    public void A_launch_with_tray_starts_hidden_in_the_tray_unless_elevated_which_runs_window_only()
    {
        var signIn = AppLaunch.Of(["--tray"], isElevated: false);
        var plain = AppLaunch.Of([], isElevated: false);
        var elevated = AppLaunch.Of(["--TRAY"], isElevated: true);

        Assert.Equal((true, true, false), (signIn.StartInTray, signIn.HasTray, signIn.ShowsWindowAtStart));
        Assert.Equal((false, true, true), (plain.StartInTray, plain.HasTray, plain.ShowsWindowAtStart));
        Assert.Equal((true, false, true), (elevated.StartInTray, elevated.HasTray, elevated.ShowsWindowAtStart));
        Assert.Equal(signIn.InstanceKey, plain.InstanceKey);
        Assert.NotEqual(plain.InstanceKey, elevated.InstanceKey);
    }

    /// <summary>The built app, or <see langword="null"/> when it is not built.</summary>
    private static string? AppExecutable()
    {
        var directory = typeof(SingleInstanceTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "AppOutputDirectory").Value!;
        return Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "ShadowBackup.exe", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
    }

    /// <summary>Starts the app, on a service pipe nobody listens on (it does not touch the installed service).</summary>
    private static Process Launch(string exe, params string[] arguments)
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
    private static bool HasLoaded(Process process, string module)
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

    private static async Task<bool> WaitForExitAsync(Process process)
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

    private static async Task<bool> UntilAsync(Func<bool> condition)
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
