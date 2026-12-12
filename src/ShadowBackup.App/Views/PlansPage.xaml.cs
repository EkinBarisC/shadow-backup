using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

/// <summary>Plans. Buttons bind the ViewModels' commands; the code here only keeps selections in step and refreshes on arrival.</summary>
public sealed partial class PlansPage : Page
{
    public PlansPage()
    {
        ViewModel = App.Services.GetRequiredService<PlansViewModel>();
        InitializeComponent();
    }

    public PlansViewModel ViewModel { get; }

    public static Visibility Hidden(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static bool Not(bool value) => !value;

    /// <summary>The editor takes the page's place while it is open.</summary>
    public static Visibility EditorShown(PlansSidePanel side) => side == PlansSidePanel.Editor ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The list (or the empty state) shows while the editor is closed.</summary>
    public static Visibility ListShown(PlansSidePanel side) => side == PlansSidePanel.Editor ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>The recent runs show beside the list while no form is open (the form wins: <see cref="PlansViewModel.SidePanel"/>).</summary>
    public static Visibility RecentRunsShown(PlansSidePanel side) => side == PlansSidePanel.RecentRuns ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The side column is there only for the recent runs.</summary>
    public static GridLength SideWidth(PlansSidePanel side) => side == PlansSidePanel.RecentRuns ? new GridLength(380) : new GridLength(0);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.RefreshCommand.Execute(null);
    }

    private void OnRepositoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.Editor is { } editor && RepositoryChoice.SelectedItem is RepositoryChoice choice && choice != editor.SelectedRepository)
        {
            editor.SelectedRepository = choice;
        }
    }

    private void OnTriggerKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: TriggerItem trigger, SelectedItem: Choice<TriggerKind> kind } && kind != trigger.Kind)
        {
            trigger.Kind = kind;
        }
    }

    private void OnTriggerUnitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: TriggerItem trigger, SelectedItem: Choice<IntervalUnit> unit } && unit != trigger.Unit)
        {
            trigger.Unit = unit;
        }
    }
}
