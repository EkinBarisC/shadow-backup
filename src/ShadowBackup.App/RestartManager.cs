using System.Runtime.InteropServices;

using Microsoft.UI.Xaml;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// The app's part in Windows' Restart Manager, which an MSI upgrade or repair uses when the app's files are in use: the
/// tray app registers to be started again (in the tray), and every instance closes the tidy way when Windows asks it to
/// end (<c>WM_QUERYENDSESSION</c> then <c>WM_ENDSESSION</c>, sent to the app's window even while it is hidden). The
/// installer thus closes the app in every session and starts it again where it ran.
/// </summary>
internal static unsafe partial class RestartManager
{
    private const uint QueryEndSession = 0x0011; // WM_QUERYENDSESSION
    private const uint EndSession = 0x0016; // WM_ENDSESSION
    private const nuint SubclassId = 1;

    // Not after a crash or a hang (the user starts it again), nor after a reboot for an update (the sign-in entry does).
    private const uint RestartNoCrashHangOrReboot = 0x1 | 0x2 | 0x8; // RESTART_NO_CRASH | RESTART_NO_HANG | RESTART_NO_REBOOT

    private static Action? s_ending;

    /// <summary>
    /// Registers the tray app to be started again with <see cref="AppLaunch.TrayArgument"/> after the Restart Manager
    /// closed it. An elevated, window-only instance is not started again: it would not be elevated.
    /// </summary>
    public static void RegisterForRestart(AppLaunch launch)
    {
        if (launch.HasTray)
        {
            Marshal.ThrowExceptionForHR(RegisterApplicationRestart(AppLaunch.TrayArgument, RestartNoCrashHangOrReboot));
        }
    }

    /// <summary>Calls <paramref name="ending"/> on the UI thread when Windows ends the app (its session, or the Restart Manager).</summary>
    public static void OnEnding(Window window, Action ending)
    {
        s_ending = ending;
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (!SetWindowSubclass(handle, &WindowProcedure, SubclassId, 0))
        {
            throw new InvalidOperationException("The app cannot watch for the end of its session.");
        }
    }

    [UnmanagedCallersOnly]
    private static IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, nuint id, nuint data)
    {
        switch (message)
        {
            case QueryEndSession:
                // The app has nothing to save: it may always end.
                return 1;
            case EndSession when wParam != 0:
                try
                {
                    s_ending?.Invoke();
                }
#pragma warning disable CA1031 // An exception must not cross into Windows (it would end the process at once).
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    System.Diagnostics.Trace.TraceError($"Ending the app at sign-out failed: {ex}");
                }

                return 0;
            default:
                return DefSubclassProc(window, message, wParam, lParam);
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string commandLine, uint flags);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(IntPtr window, delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, nuint, nuint, IntPtr> procedure, nuint id, nuint data);

    [LibraryImport("comctl32.dll")]
    private static partial IntPtr DefSubclassProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
