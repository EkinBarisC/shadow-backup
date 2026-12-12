using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Views;

/// <summary>Repositories. Buttons bind the ViewModels' commands; the code here only keeps the add form's location and mode in step and refreshes on arrival.</summary>
public sealed partial class RepositoriesPage : Page
{
    public RepositoriesPage()
    {
        ViewModel = App.Services.GetRequiredService<RepositoriesViewModel>();
        InitializeComponent();
    }

    public RepositoriesViewModel ViewModel { get; }

    public static bool Not(bool value) => !value;

    public static int ModeIndex(bool createNew) => createNew ? 0 : 1;

    /// <summary>The location kind: a connected disk (0) or a network share (1).</summary>
    public static int LocationIndex(bool useShare) => useShare ? 1 : 0;

    public static Visibility Hidden(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>A drive that already holds a repository of this PC is shown dimmed: it can't be chosen.</summary>
    public static double DriveOpacity(bool selectable) => selectable ? 1 : 0.5;

    /// <summary>The password field: always for a new repository; for attaching, unless the recovery key is used.</summary>
    public static Visibility PasswordShown(bool createNew, bool useRecoveryKey) => createNew || !useRecoveryKey ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility RecoveryKeyShown(bool createNew, bool useRecoveryKey) => !createNew && useRecoveryKey ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The repository's icon: a drive, an external drive or a network share (Segoe Fluent Icons).</summary>
    public static string GlyphOf(DestinationKind kind) => kind switch
    {
        DestinationKind.External => "\uE88E",
        DestinationKind.Smb => "\uE8CE",
        _ => "\uEDA2",
    };

    /// <summary>The status dot "ready": neither a run in progress nor a problem.</summary>
    public static Visibility ReadyDot(bool running, bool problem) => running || problem ? Visibility.Collapsed : Visibility.Visible;

    public static GridLength SideWidth(bool open) => open ? new GridLength(2, GridUnitType.Star) : new GridLength(0);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.RefreshCommand.Execute(null);
    }

    private void OnLocationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.Add is { } form && sender is RadioButtons kinds && kinds.SelectedIndex >= 0)
        {
            form.UseShare = kinds.SelectedIndex == 1;
        }
    }

    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.Add is { } form && sender is RadioButtons modes && modes.SelectedIndex >= 0)
        {
            form.CreateNew = modes.SelectedIndex == 0;
        }
    }
}
