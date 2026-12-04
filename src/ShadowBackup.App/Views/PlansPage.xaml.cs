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

    public static Visibility EditorShown(PlanEditorViewModel? editor) => editor is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>The recent runs show while no form is open (the form wins).</summary>
    public static Visibility RecentRunsShown(PlanEditorViewModel? editor, PlanItem? plan) =>
        editor is null && plan is not null ? Visibility.Visible : Visibility.Collapsed;

    public static GridLength SideWidth(PlanEditorViewModel? editor, PlanItem? plan) =>
        editor is null && plan is null ? new GridLength(0) : new GridLength(2, GridUnitType.Star);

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
