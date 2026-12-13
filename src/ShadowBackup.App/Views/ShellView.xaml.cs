using System.ComponentModel;

using Microsoft.UI.Xaml;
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
        Navigation.MenuItemsSource = MainPages(ViewModel.Pages);
        Navigation.FooterMenuItemsSource = FooterPages(ViewModel.Pages);
        ViewModel.PropertyChanged += OnViewModelChanged;
        ShowPage(ViewModel.CurrentPage);
    }

    public ShellViewModel ViewModel { get; }

    /// <summary>The window's title bar: the area that drags the window.</summary>
    internal UIElement TitleBarElement => TitleBar;

    public static bool Not(bool value) => !value;

    /// <summary>The screens at the top of the navigation pane: all but Settings.</summary>
    private static List<NavigationItem> MainPages(IReadOnlyList<NavigationItem> pages) => [.. pages.Where(item => item.Page != PageKind.Settings)];

    /// <summary>The screens pinned to the bottom of the navigation pane: Settings.</summary>
    private static List<NavigationItem> FooterPages(IReadOnlyList<NavigationItem> pages) => [.. pages.Where(item => item.Page == PageKind.Settings)];

    /// <summary>The Segoe Fluent Icons glyph of a screen in the navigation pane.</summary>
    public static string GlyphOf(PageKind page) => page switch
    {
        PageKind.Plans => "\uE787",        // Calendar
        PageKind.Repositories => "\uEDA2", // HardDrive
        PageKind.Restore => "\uE81C",      // History: a clock with an arrow going back
        PageKind.Activity => "\uE95E",     // Health: a pulse line
        PageKind.Settings => "\uE713",     // Settings
        _ => "\uE80F",                     // Home
    };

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
            // A screen that moves to another (Home's "Activity") gets the shell to ask it of.
            ContentFrame.Navigate(type, ViewModel);
        }
    }
}
