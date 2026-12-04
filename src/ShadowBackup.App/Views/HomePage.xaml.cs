using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

public sealed partial class HomePage : Page
{
    public HomePage()
    {
        ViewModel = App.Services.GetRequiredService<HomeViewModel>();
        InitializeComponent();
    }

    public HomeViewModel ViewModel { get; }

    /// <summary>The overall status's InfoBar severity: its icon and colour, which repeat what its title says.</summary>
    public static InfoBarSeverity SeverityOf(ProtectionStatus status) => status switch
    {
        ProtectionStatus.Protected => InfoBarSeverity.Success,
        ProtectionStatus.NeedsAttention => InfoBarSeverity.Warning,
        _ => InfoBarSeverity.Error,
    };

    public static bool HasText(string text) => !string.IsNullOrEmpty(text);
}
