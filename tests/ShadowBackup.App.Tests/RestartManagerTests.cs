using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using ShadowBackup.App.Shell;
using ShadowBackup.App.Tests.Harness;

namespace ShadowBackup.App.Tests;

/// <summary>
/// The built tray app under Windows' Restart Manager, as an MSI upgrade drives it when the app's files are in use: the
/// app is restartable, closes cleanly when asked, and starts again in the tray afterwards.
/// </summary>
[Collection(BuiltApp.Collection)]
public sealed partial class RestartManagerTests
{
    [Fact]
    public async Task The_tray_app_closes_cleanly_when_the_Restart_Manager_asks_and_is_started_again_in_the_tray()
    {
        var exe = BuiltApp.RequireExecutable();
        BuiltApp.SkipWhenAnotherRunsInThisSession();
        using var app = BuiltApp.Launch(exe, AppLaunch.TrayArgument);
        Process? restarted = null;
        using var session = RestartManagerSession.Start();
        try
        {
            Assert.True(await BuiltApp.UntilAsync(() => BuiltApp.HasLoaded(app, "Microsoft.ui.xaml.dll")), "The app did not start XAML.");
            session.Register(app);

            // Once started, the app has windows the Restart Manager can ask to close, and the tray app is registered for
            // restart. Elevated (the elevated CI leg), the launch is a window-only instance, which is not: it would not
            // come back elevated.
            var tray = !Elevation.IsElevated;
            Assert.True(
                await BuiltApp.UntilAsync(() => session.Affected().Any(p => p.ProcessId == app.Id && p.Restartable == tray && p.ClosesByWindowMessage)),
                $"The Restart Manager cannot close the app, or {(tray ? "cannot" : "would")} restart it: {string.Join(", ", session.Affected())}");

            var shutDown = session.Shutdown();
            var ended = await BuiltApp.WaitForExitAsync(app);

            Assert.Equal(0, shutDown);
            Assert.True(ended, "The app did not end when the Restart Manager asked.");
            Assert.Equal(0, app.ExitCode);
            if (!tray)
            {
                return;
            }

            Assert.Equal(0, session.Restart());
            Assert.True(
                await BuiltApp.UntilAsync(() => (restarted = Running(exe).FirstOrDefault(p => p.Id != app.Id)) is not null),
                "The Restart Manager did not start the app again.");
            Assert.Contains(AppLaunch.TrayArgument, CommandLine(restarted!), StringComparison.Ordinal);
        }
        finally
        {
            if (!app.HasExited)
            {
                app.Kill();
            }

            foreach (var process in Running(exe))
            {
                using (process)
                {
                    process.Kill();
                }
            }
        }
    }

    /// <summary>The running processes of <paramref name="exe"/>.</summary>
    private static List<Process> Running(string exe) =>
        [.. Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)).Where(process =>
        {
            try
            {
                return string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return false;
            }
        })];

    /// <summary>The command line <paramref name="process"/> was started with (WMI's Win32_Process, through PowerShell).</summary>
    private static string CommandLine(Process process)
    {
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true };
        string[] arguments = ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", $"(Get-CimInstance Win32_Process -Filter 'ProcessId = {process.Id}').CommandLine"];
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var powershell = Process.Start(start)!;
        var output = powershell.StandardOutput.ReadToEnd();
        powershell.WaitForExit();
        return output.Trim();
    }

    /// <summary>A Restart Manager session over the processes a test registers (never any other).</summary>
    private sealed unsafe partial class RestartManagerSession : IDisposable
    {
        private const int MoreData = 234;
        private const int MainWindowApp = 1; // RmMainWindow
        private const int OtherWindowApp = 2; // RmOtherWindow

        private readonly uint _handle;

        private RestartManagerSession(uint handle) => _handle = handle;

        public static RestartManagerSession Start()
        {
            var key = new char[33]; // CCH_RM_SESSION_KEY + 1
            Assert.Equal(0, RmStartSession(out var handle, 0, key));
            return new RestartManagerSession(handle);
        }

        public void Register(Process process)
        {
            var fileTime = process.StartTime.ToFileTime();
            UniqueProcess[] processes = [new UniqueProcess { ProcessId = (uint)process.Id, StartTimeLow = (uint)fileTime, StartTimeHigh = (uint)(fileTime >> 32) }];
            Assert.Equal(0, RmRegisterResources(_handle, 0, null, 1, processes, 0, null));
        }

        public IReadOnlyList<(int ProcessId, bool Restartable, bool ClosesByWindowMessage)> Affected()
        {
            var count = 0u;
            var result = RmGetList(_handle, out var needed, ref count, null, out _);
            if (result == 0)
            {
                return [];
            }

            Assert.Equal(MoreData, result);
            var infos = new ProcessInfo[needed];
            count = needed;
            fixed (ProcessInfo* first = infos)
            {
                Assert.Equal(0, RmGetList(_handle, out _, ref count, first, out _));
            }

            return [.. infos.Take((int)count).Select(info => ((int)info.Process.ProcessId, info.Restartable != 0, info.ApplicationType is MainWindowApp or OtherWindowApp))];
        }

        /// <summary>Asks the registered processes to close (not forced), as an MSI's files-in-use handling does.</summary>
        public int Shutdown() => RmShutdown(_handle, 0, IntPtr.Zero);

        /// <summary>Starts again the processes the shutdown closed that registered for restart.</summary>
        public int Restart() => RmRestart(_handle, 0, IntPtr.Zero);

        public void Dispose() => _ = RmEndSession(_handle);

        [LibraryImport("rstrtmgr.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int RmStartSession(out uint handle, uint flags, [Out] char[] sessionKey);

        [LibraryImport("rstrtmgr.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int RmRegisterResources(uint handle, uint fileCount, string[]? files, uint processCount, [In] UniqueProcess[] processes, uint serviceCount, string[]? services);

        [LibraryImport("rstrtmgr.dll")]
        private static partial int RmGetList(uint handle, out uint needed, ref uint count, ProcessInfo* infos, out uint rebootReasons);

        [LibraryImport("rstrtmgr.dll")]
        private static partial int RmShutdown(uint handle, uint flags, IntPtr status);

        [LibraryImport("rstrtmgr.dll")]
        private static partial int RmRestart(uint handle, uint reserved, IntPtr status);

        [LibraryImport("rstrtmgr.dll")]
        private static partial int RmEndSession(uint handle);
    }

    /// <summary>RM_UNIQUE_PROCESS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct UniqueProcess
    {
        public uint ProcessId;
        public uint StartTimeLow;
        public uint StartTimeHigh;
    }

    /// <summary>RM_PROCESS_INFO.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public UniqueProcess Process;
        public AppName Name;
        public ServiceShortName ServiceName;
        public int ApplicationType;
        public uint AppStatus;
        public uint SessionId;
        public int Restartable;
    }

    [InlineArray(256)]
    private struct AppName
    {
        private ushort _first;
    }

    [InlineArray(64)]
    private struct ServiceShortName
    {
        private ushort _first;
    }
}
