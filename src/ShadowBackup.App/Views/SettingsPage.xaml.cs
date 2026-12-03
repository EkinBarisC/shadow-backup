using Microsoft.Extensions.DependencyInjection;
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
}
