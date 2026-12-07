using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;

namespace ShadowBackup.App.Tests;

/// <summary>
/// One app instance per session: the built app, launched for real. The tray app starts hidden with <c>--tray</c>; a
/// second launch hands over to it (it shows its window) and exits. Also how a launch is read (tray or window-only).
/// </summary>
[Collection(BuiltApp.Collection)]
public sealed class SingleInstanceTests
{
    [Fact]
    public async Task A_second_launch_activates_the_first_instance_and_exits()
    {
        var exe = BuiltApp.RequireExecutable();
        BuiltApp.SkipWhenAnotherRunsInThisSession();

        using var first = BuiltApp.Launch(exe, AppLaunch.TrayArgument);
        try
        {
            // XAML loads only after Program.Main has registered the instance key, so from here on a second launch is
            // redirected to the first. The launch comes while the first is still starting up (before App.OnLaunched),
            // which must not lose it.
            Assert.True(await BuiltApp.UntilAsync(() => BuiltApp.HasLoaded(first, "Microsoft.ui.xaml.dll")), "The first instance did not start XAML.");
            first.Refresh();
            Assert.False(first.HasExited, "The first instance ended.");
            var windowAtStart = first.MainWindowHandle;

            using var second = BuiltApp.Launch(exe);
            var secondEnded = await BuiltApp.WaitForExitAsync(second);
            var shown = await BuiltApp.UntilAsync(() =>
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
}
