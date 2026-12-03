using System.Runtime.InteropServices;
using System.Security.Principal;

using Microsoft.Windows.AppLifecycle;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// The entry point: one instance per session (<see cref="AppInstance"/> redirection). A second launch hands its
/// activation (a plain launch, the sign-in entry, a toast click) to the first instance, which shows its window, and
/// exits; only the first starts XAML.
/// </summary>
internal static partial class Program
{
    /// <summary>How this process runs (tray or window-only), decided before XAML starts.</summary>
    public static AppLaunch Launch { get; private set; } = AppLaunch.Of([], isElevated: false);

    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Launch = AppLaunch.Of(args, IsElevated());
        var first = AppInstance.FindOrRegisterForKey(Launch.InstanceKey);
        if (!first.IsCurrent)
        {
            RedirectTo(first, AppInstance.GetCurrent().GetActivatedEventArgs());
            return 0;
        }

        ApplyLanguage();
        XamlGeneratedProgram.XamlGeneratedMain();
        return 0;
    }

    /// <summary>
    /// Applies the language chosen in Settings before XAML loads any resource: the resource loader's language and the
    /// threads' UI culture. Without a choice, Windows' display language applies.
    /// </summary>
    private static void ApplyLanguage()
    {
        var language = AppLanguage.Supported(new JsonAppSettingsStore(AppDataFolder.SettingsFile).Load().Language);
        if (language is not null)
        {
            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = language;
            AppLanguage.ApplyUiCulture(language);
        }
    }

    /// <summary>Whether this process runs elevated (an administrator's full token).</summary>
    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// Hands this launch to <paramref name="first"/> and lets its window come to the front. The redirect is awaited on
    /// another thread while this STA thread keeps pumping COM, as the redirect needs.
    /// </summary>
    private static void RedirectTo(AppInstance first, AppActivationArguments activation)
    {
        using var redirected = new ManualResetEvent(false);
        _ = Task.Run(() =>
        {
            try
            {
                first.RedirectActivationToAsync(activation).AsTask().Wait();
            }
            finally
            {
                redirected.Set();
            }
        });
        _ = CoWaitForMultipleObjects(0, uint.MaxValue, 1, [redirected.SafeWaitHandle.DangerousGetHandle()], out _);

        // Windows lets a process that just received input give the foreground away: allow the first instance to take it.
        _ = AllowSetForegroundWindow((uint)first.ProcessId);
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoWaitForMultipleObjects(uint flags, uint timeout, uint count, [In] IntPtr[] handles, out uint index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);
}
