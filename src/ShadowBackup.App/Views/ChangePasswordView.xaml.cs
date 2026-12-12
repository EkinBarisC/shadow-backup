using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

/// <summary>The change-password form; the code here only shows or hides what is typed in both fields.</summary>
public sealed partial class ChangePasswordView : UserControl
{
    public ChangePasswordView()
    {
        ViewModel = App.Services.GetRequiredService<RepositoriesViewModel>();
        InitializeComponent();
    }

    public RepositoriesViewModel ViewModel { get; }

    public static Visibility Hidden(bool shown) => shown ? Visibility.Collapsed : Visibility.Visible;

    private void OnRevealChanged(object sender, RoutedEventArgs e)
    {
        var mode = RevealButton.IsChecked == true ? PasswordRevealMode.Visible : PasswordRevealMode.Hidden;
        NewPasswordBox.PasswordRevealMode = mode;
        ConfirmPasswordBox.PasswordRevealMode = mode;
    }
}
