using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
        Diagnostics = App.Services.GetRequiredService<DiagnosticsViewModel>();
        InitializeComponent();
    }

    public SettingsViewModel ViewModel { get; }

    public DiagnosticsViewModel Diagnostics { get; }

    /// <summary>Makes the bundle and shows it in the dialog, where the user unticks files and saves it as a zip.</summary>
    private async void OnCreateDiagnostics(object sender, RoutedEventArgs e)
    {
        DiagnosticsDialog.XamlRoot = XamlRoot;
        var shown = DiagnosticsDialog.ShowAsync();
        await Diagnostics.CreateCommand.ExecuteAsync(null).ConfigureAwait(true);
        if (!Diagnostics.HasFiles)
        {
            DiagnosticsDialog.Hide();
        }

        await shown;
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LanguageBox.SelectedItem is Choice<string?> choice && choice != ViewModel.SelectedLanguage)
        {
            ViewModel.SelectedLanguage = choice;
        }
    }
}
