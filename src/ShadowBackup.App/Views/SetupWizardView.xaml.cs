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

    /// <summary>Whether the strength meter's segment <paramref name="segment"/> (1 to 3) is filled: a fair password fills two, a strong one three.</summary>
    public static Visibility Segment(PasswordStrength strength, int segment) =>
        strength >= PasswordStrength.Fair && (int)strength >= segment ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>A weak password fills the first segment only, in the warning colour.</summary>
    public static Visibility WeakSegment(PasswordStrength strength) => strength == PasswordStrength.Weak ? Visibility.Visible : Visibility.Collapsed;

    private void OnDestinationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DestinationList.SelectedItem is DestinationChoice choice)
        {
            ViewModel.SelectedDestination = choice;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => ViewModel.Close();

    private void OnBack(object sender, RoutedEventArgs e) => ViewModel.Back();
}
