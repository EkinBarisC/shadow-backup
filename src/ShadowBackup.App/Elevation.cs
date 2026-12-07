using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;

using Microsoft.UI.Xaml;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// Whether this instance runs elevated, and "Restart as administrator": a new instance started with the <c>runas</c>
/// verb (Windows asks for consent), after which this one closes, its tray icon removed. The elevated instance is window-only (see
/// <see cref="AppHost"/>): no toasts, and no tray or idle reports.
/// </summary>
internal sealed class WindowsElevation : IElevation
{
    private const int ErrorCancelled = 1223;

    public bool IsElevated { get; } = CurrentIsElevated();

    public bool RestartElevated()
    {
        try
        {
            using var elevated = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            // The user declined the consent prompt: this instance goes on.
            return false;
        }

        _ = ((App)Application.Current).ExitAsync();
        return true;
    }

    private static bool CurrentIsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

/// <summary>
/// "Update now"'s installer: <c>msiexec /i &lt;MSI&gt; /l*v &lt;log&gt;</c> through <c>ShellExecute</c> with the <c>runas</c>
/// verb, so Windows asks for consent (or an administrator's credentials) once and msiexec shows the MSI's normal UI.
/// </summary>
internal sealed class ElevatedInstallerLauncher : IInstallerLauncher
{
    private const int ErrorCancelled = 1223;

    public bool StartElevated(string msiPath, string logPath)
    {
        var msiexec = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");
        try
        {
            using var installer = Process.Start(new ProcessStartInfo(msiexec, $"/i \"{msiPath}\" /l*v \"{logPath}\"") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            // The user declined the UAC prompt: nothing started, nothing changed.
            return false;
        }

        return true;
    }
}

/// <summary>An elevated instance shows no toasts (an elevated process cannot); it shows its state in the window only.</summary>
internal sealed class WindowOnlyNotifications : INotifications
{
    public event EventHandler<ToastActivatedEventArgs>? Activated
    {
        add { }
        remove { }
    }

    public void Show(Toast toast)
    {
    }
}

/// <summary>
/// Prints text on the default printer through Notepad (<c>notepad /p</c>). The text lives in a temp file only while it
/// prints, then the file is deleted (it may be a recovery key).
/// </summary>
internal sealed class NotepadPrinter : IPrinter
{
    private static readonly TimeSpan PrintLimit = TimeSpan.FromMinutes(2);

    public async Task<bool> PrintAsync(string title, string text)
    {
        var folder = Directory.CreateTempSubdirectory("ShadowBackup-print-");
        var file = Path.Combine(folder.FullName, string.Concat(title.Split(Path.GetInvalidFileNameChars())));
        try
        {
            await File.WriteAllTextAsync(file, text).ConfigureAwait(true);
            var start = new ProcessStartInfo("notepad.exe") { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("/p");
            start.ArgumentList.Add(file);
            using var notepad = Process.Start(start);
            if (notepad is null)
            {
                return false;
            }

            using var limit = new CancellationTokenSource(PrintLimit);
            await notepad.WaitForExitAsync(limit.Token).ConfigureAwait(true);
            return notepad.ExitCode == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            try
            {
                folder.Delete(recursive: true);
            }
            catch (IOException)
            {
                // Notepad still holds it; the temp folder is cleaned up later.
            }
        }
    }
}
