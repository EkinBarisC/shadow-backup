using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

using ShadowBackup.App.Shell;
using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

public sealed partial class RepositoriesPage : Page
{
    public RepositoriesPage()
    {
        ViewModel = App.Services.GetRequiredService<RepositoriesViewModel>();
        Strings = App.Services.GetRequiredService<IStrings>();
        InitializeComponent();
    }

    public RepositoriesViewModel ViewModel { get; }

    private IStrings Strings { get; }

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
        _ = ViewModel.RefreshAsync();
    }

    private static RepositoryItem? ItemOf(object sender) => (sender as FrameworkElement)?.DataContext as RepositoryItem;

    private void OnRefresh(object sender, RoutedEventArgs e) => _ = ViewModel.RefreshAsync();

    private void OnRestartAsAdministrator(object sender, RoutedEventArgs e) => ViewModel.RestartAsAdministrator();

    private void OnAdd(object sender, RoutedEventArgs e) => ViewModel.StartAdd();

    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.Add is { } form && sender is RadioButtons modes && modes.SelectedIndex >= 0)
        {
            form.CreateNew = modes.SelectedIndex == 0;
        }
    }

    private void OnBrowse(object sender, RoutedEventArgs e) => _ = ViewModel.Add?.BrowseAsync();

    private void OnSaveAdd(object sender, RoutedEventArgs e) => _ = ViewModel.SaveAddAsync();

    private void OnCloseAdd(object sender, RoutedEventArgs e) => ViewModel.CloseAdd();

    private void OnCopyKey(object sender, RoutedEventArgs e) => ViewModel.RecoveryKey?.Copy();

    private void OnSaveKey(object sender, RoutedEventArgs e) => _ = ViewModel.RecoveryKey?.SaveAsync();

    private void OnPrintKey(object sender, RoutedEventArgs e) => _ = ViewModel.RecoveryKey?.PrintAsync();

    private void OnCloseKey(object sender, RoutedEventArgs e) => ViewModel.CloseRecoveryKey();

    private void OnVerify(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } repository)
        {
            _ = ViewModel.VerifyAsync(repository, dataSample: false);
        }
    }

    private void OnVerifyData(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } repository)
        {
            _ = ViewModel.VerifyAsync(repository, dataSample: true);
        }
    }

    private void OnUnlock(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } repository)
        {
            ViewModel.StartUnlock(repository);
        }
    }

    private void OnConfirmUnlock(object sender, RoutedEventArgs e) => _ = ViewModel.ConfirmUnlockAsync();

    private void OnCancelUnlock(object sender, RoutedEventArgs e) => ViewModel.CancelUnlock();

    private void OnNewRecoveryKey(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } repository)
        {
            _ = ViewModel.NewRecoveryKeyAsync(repository);
        }
    }

    private async void OnForgetKey(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } repository)
        {
            return;
        }

        ViewModel.RequestForgetKey(repository);
        if (await ConfirmAsync("Repositories_ForgetKeyTitle", ViewModel.ForgetKeyConfirmation, "Repositories_ForgetKeyConfirm"))
        {
            await ViewModel.ConfirmForgetKeyAsync();
        }
        else
        {
            ViewModel.CancelForgetKey();
        }
    }

    private void OnChangePassword(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } repository)
        {
            ViewModel.StartChangePassword(repository);
        }
    }

    private void OnConfirmChangePassword(object sender, RoutedEventArgs e) => _ = ViewModel.ConfirmChangePasswordAsync();

    private void OnCancelChangePassword(object sender, RoutedEventArgs e) => ViewModel.CancelChangePassword();

    private void OnEditMaintenance(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } repository)
        {
            _ = ViewModel.EditMaintenanceAsync(repository);
        }
    }

    private void OnSaveMaintenance(object sender, RoutedEventArgs e) => _ = ViewModel.SaveMaintenanceAsync();

    private void OnCloseMaintenance(object sender, RoutedEventArgs e) => ViewModel.CloseMaintenance();

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } repository)
        {
            return;
        }

        ViewModel.RequestRemove(repository);
        if (await ConfirmAsync("Repositories_RemoveTitle", ViewModel.RemoveConfirmation, "Repositories_RemoveConfirm"))
        {
            await ViewModel.ConfirmRemoveAsync();
        }
        else
        {
            ViewModel.CancelRemove();
        }
    }

    private async Task<bool> ConfirmAsync(string titleKey, string text, string confirmKey)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Strings.Text(titleKey),
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Strings.Text(confirmKey),
            CloseButtonText = Strings.Text("Repositories_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
