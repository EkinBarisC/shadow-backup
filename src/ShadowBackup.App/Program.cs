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
    /// <summary>
    /// The app's AppUserModelID. The installer's Start menu shortcut carries the same one, so toasts (which use the
    /// process's explicit ID) and the shortcut are one app to Windows: its name and icon on toasts, one taskbar group.
    /// </summary>
    public const string AppUserModelId = "ShadowBackup.App";

    /// <summary>How this process runs (tray or window-only), decided before XAML starts.</summary>
    public static AppLaunch Launch { get; private set; } = AppLaunch.Of([], isElevated: false);

    /// <summary>The app's resources in the language it shows (and the switch between languages), made before XAML starts.</summary>
    public static AppResources Resources { get; private set; } = null!;

    /// <summary>Launches redirected to this instance, held from the moment it owns the key until the app takes them.</summary>
    public static RedirectedLaunches Redirected { get; } = new();

    [STAThread]
    private static int Main(string[] args)
    {
        // Before anything registers with the shell (toasts, windows): the ID they all use.
        Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(AppUserModelId));
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Launch = AppLaunch.Of(args, IsElevated());
        var first = AppInstance.FindOrRegisterForKey(Launch.InstanceKey);
        if (!first.IsCurrent)
        {
            RedirectTo(first, AppInstance.GetCurrent().GetActivatedEventArgs());
            return 0;
        }

        // From now on a second launch is redirected here, possibly long before App.OnLaunched: listen right away so
        // none is lost while the app starts.
        AppInstance.GetCurrent().Activated += (_, activation) => Redirected.Add(activation);
        RestartManager.RegisterForRestart(Launch);
        ApplyLanguage();
        XamlGeneratedProgram.XamlGeneratedMain();
        return 0;
    }

    /// <summary>
    /// Applies the language chosen in Settings before XAML loads any resource: the resources' language and the threads'
    /// UI culture. Without a choice, Windows' display language applies. A later choice applies at once (<see cref="AppResources"/>).
    /// </summary>
    private static void ApplyLanguage()
    {
        Resources = new AppResources();
        Resources.Apply(new JsonAppSettingsStore(AppDataFolder.SettingsFile).Load().Language);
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

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);

    [LibraryImport("ole32.dll")]
    private static partial int CoWaitForMultipleObjects(uint flags, uint timeout, uint count, [In] IntPtr[] handles, out uint index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);
}

/// <summary>
/// Redirected launches: those that arrive before <see cref="Attach"/> are held and handed over when it is called; later
/// ones go straight to the handler. <see cref="AppInstance.Activated"/> drops a redirect that nobody listens to.
/// </summary>
internal sealed class RedirectedLaunches
{
    private readonly Lock _gate = new();
    private readonly List<AppActivationArguments> _held = [];
    private Action<AppActivationArguments>? _handler;

    public void Add(AppActivationArguments activation)
    {
        Action<AppActivationArguments>? handler;
        lock (_gate)
        {
            handler = _handler;
            if (handler is null)
            {
                _held.Add(activation);
                return;
            }
        }

        handler(activation);
    }

    /// <summary>Hands the held launches, then every later one, to <paramref name="handler"/>.</summary>
    public void Attach(Action<AppActivationArguments> handler)
    {
        AppActivationArguments[] held;
        lock (_gate)
        {
            _handler = handler;
            held = [.. _held];
            _held.Clear();
        }

        foreach (var activation in held)
        {
            handler(activation);
        }
    }

    /// <summary>Drops every later launch: the app is shutting down.</summary>
    public void Detach()
    {
        lock (_gate)
        {
            _handler = static _ => { };
        }
    }
}
