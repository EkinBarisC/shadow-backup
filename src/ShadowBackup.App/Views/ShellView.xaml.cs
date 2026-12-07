using System.ComponentModel;

using Microsoft.UI.Xaml.Controls;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

/// <summary>The window's content: the connection banner, the navigation pane and the screen shown.</summary>
public sealed partial class ShellView : UserControl
{
    internal ShellView(ShellViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        ViewModel.PropertyChanged += OnViewModelChanged;
        ShowPage(ViewModel.CurrentPage);
    }

    public ShellViewModel ViewModel { get; }

    public static bool Not(bool value) => !value;

    /// <summary>The banner's severity: an error for a problem, information while connecting.</summary>
    public static InfoBarSeverity SeverityOf(bool isProblem) => isProblem ? InfoBarSeverity.Error : InfoBarSeverity.Informational;

    private void OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationItem item)
        {
            ViewModel.CurrentPage = item.Page;
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.CurrentPage))
        {
            ShowPage(ViewModel.CurrentPage);
        }
    }

    private void ShowPage(PageKind page)
    {
        Navigation.SelectedItem = ViewModel.Pages.First(item => item.Page == page);
        var type = page switch
        {
            PageKind.Plans => typeof(PlansPage),
            PageKind.Repositories => typeof(RepositoriesPage),
            PageKind.Restore => typeof(RestorePage),
            PageKind.Activity => typeof(ActivityPage),
            PageKind.Settings => typeof(SettingsPage),
            _ => typeof(HomePage),
        };
        if (ContentFrame.CurrentSourcePageType != type)
        {
            ContentFrame.Navigate(type);
        }
    }
}
