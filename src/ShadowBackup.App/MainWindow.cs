using Microsoft.UI.Xaml;

using ShadowBackup.App.Shell;
using ShadowBackup.App.ViewModels;
using ShadowBackup.App.Views;

namespace ShadowBackup.App;

/// <summary>
/// The app's one window. Its content (<see cref="ShellView"/>) is built for a <see cref="ShellViewModel"/>; a language
/// switch gives it a new one, so the window keeps its place, size, state and owner role (pickers, dialogs) throughout.
/// </summary>
public sealed partial class MainWindow : Window
{
    internal MainWindow()
    {
        ExtendsContentIntoTitleBar = false;
    }

    /// <summary>Shows <paramref name="shell"/>'s screens in a new content, and the title in <paramref name="strings"/>' language.</summary>
    internal void ShowShell(ShellViewModel shell, IStrings strings)
    {
        Title = strings.Text("AppTitle");
        Content = new ShellView(shell);
    }
}
