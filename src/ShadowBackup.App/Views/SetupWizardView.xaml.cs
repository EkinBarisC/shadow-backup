using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

public sealed partial class SetupWizardView : UserControl
{
    public SetupWizardView()
    {
        ViewModel = App.Services.GetRequiredService<SetupWizardViewModel>();
        InitializeComponent();
    }

    public SetupWizardViewModel ViewModel { get; }

    /// <summary>The strength meter's value: 0 (none) to 3 (strong); the text beside it says the same in words.</summary>
    public static double StrengthValue(PasswordStrength strength) => (double)strength;

    private void OnDestinationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DestinationList.SelectedItem is DestinationChoice choice)
        {
            ViewModel.SelectedDestination = choice;
        }
    }

    private void OnScheduleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: Choice<SetupSchedule> choice })
        {
            ViewModel.Schedule = choice;
        }
    }

    private void OnRefreshDrives(object sender, RoutedEventArgs e) => _ = ViewModel.RefreshDestinationsAsync();

    private void OnCopyKey(object sender, RoutedEventArgs e) => ViewModel.RecoveryKey?.Copy();

    private void OnSaveKey(object sender, RoutedEventArgs e) => _ = ViewModel.RecoveryKey?.SaveAsync();

    private void OnPrintKey(object sender, RoutedEventArgs e) => _ = ViewModel.RecoveryKey?.PrintAsync();

    private void OnAddSource(object sender, RoutedEventArgs e) => _ = ViewModel.AddSourceAsync();

    private void OnClose(object sender, RoutedEventArgs e) => ViewModel.Close();

    private void OnBack(object sender, RoutedEventArgs e) => ViewModel.Back();

    private void OnNext(object sender, RoutedEventArgs e) => _ = ViewModel.NextAsync();
}
