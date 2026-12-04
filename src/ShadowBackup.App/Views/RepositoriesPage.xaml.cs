using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

/// <summary>Repositories. Buttons bind the ViewModels' commands; the code here only keeps the add mode in step and refreshes on arrival.</summary>
public sealed partial class RepositoriesPage : Page
{
    public RepositoriesPage()
    {
        ViewModel = App.Services.GetRequiredService<RepositoriesViewModel>();
        InitializeComponent();
    }

    public RepositoriesViewModel ViewModel { get; }

    public static Visibility Shown(object? pane) => pane is null ? Visibility.Collapsed : Visibility.Visible;

    public static bool Not(bool value) => !value;

    public static int ModeIndex(bool createNew) => createNew ? 0 : 1;

    /// <summary>The password field: always for a new repository; for attaching, unless the recovery key is used.</summary>
    public static Visibility PasswordShown(bool createNew, bool useRecoveryKey) => createNew || !useRecoveryKey ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility RecoveryKeyShown(bool createNew, bool useRecoveryKey) => !createNew && useRecoveryKey ? Visibility.Visible : Visibility.Collapsed;

    public static GridLength SideWidth(object? add, object? recoveryKey, object? unlock, object? changePassword, object? maintenance) =>
        add is null && recoveryKey is null && unlock is null && changePassword is null && maintenance is null
            ? new GridLength(0)
            : new GridLength(2, GridUnitType.Star);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.RefreshCommand.Execute(null);
    }

    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.Add is { } form && sender is RadioButtons modes && modes.SelectedIndex >= 0)
        {
            form.CreateNew = modes.SelectedIndex == 0;
        }
    }
}
