using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.Views;

public sealed partial class ActivityPage : Page
{
    /// <summary>How close to the end of a list a shown row makes it load the next page.</summary>
    private const int LoadAhead = 10;

    public ActivityPage()
    {
        ViewModel = App.Services.GetRequiredService<ActivityViewModel>();
        InitializeComponent();
    }

    public ActivityViewModel ViewModel { get; }

    public static GridLength DetailsWidth(bool open) => open ? new GridLength(360) : new GridLength(0);

    /// <summary>The fill of a run's outcome square, from the theme.</summary>
    public static Brush ToneBrush(RunTone tone) => ThemeBrush(tone switch
    {
        RunTone.Success => "AppSuccessBrush",
        RunTone.Warning => "AppWarningBrush",
        RunTone.Error => "AppErrorBrush",
        RunTone.Running => "AppAccentBrush",
        _ => "AppPendingBrush",
    });

    /// <summary>The colour of a run's outcome text, from the theme.</summary>
    public static Brush ToneTextBrush(RunTone tone) => ThemeBrush(tone switch
    {
        RunTone.Success => "AppSuccessTextBrush",
        RunTone.Warning => "AppWarningTextBrush",
        RunTone.Error => "AppErrorBrush",
        RunTone.Running => "AppAccentBrush",
        _ => "AppTextBodyBrush",
    });

    private static Brush ThemeBrush(string key) => (Brush)Application.Current.Resources[key];

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.RefreshCommand.Execute(null);
    }

    private void OnClearFilters(object sender, RoutedEventArgs e) => ViewModel.ClearFilters();

    private void OnPlanChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlanFilter.SelectedItem is Choice<string> choice && choice != ViewModel.SelectedPlan)
        {
            ViewModel.SelectedPlan = choice;
        }
    }

    private void OnRepositoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RepositoryFilter.SelectedItem is Choice<string> choice && choice != ViewModel.SelectedRepository)
        {
            ViewModel.SelectedRepository = choice;
        }
    }

    private void OnKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KindFilter.SelectedItem is Choice<RunKind> choice && choice != ViewModel.SelectedKind)
        {
            ViewModel.SelectedKind = choice;
        }
    }

    private void OnOutcomeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OutcomeFilter.SelectedItem is Choice<RunStatus> choice && choice != ViewModel.SelectedOutcome)
        {
            ViewModel.SelectedOutcome = choice;
        }
    }

    private void OnRunShown(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemIndex >= ViewModel.Runs.Count - LoadAhead)
        {
            _ = ViewModel.LoadMoreAsync();
        }
    }

    private void OnRunClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is RunRow row)
        {
            _ = ViewModel.OpenRunAsync(row.Id);
        }
    }

    private void OnCloseDetails(object sender, RoutedEventArgs e) => ViewModel.CloseDetails();

    private void OnWarningShown(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (ViewModel.Details is { } details && args.ItemIndex >= details.Warnings.Count - LoadAhead)
        {
            _ = details.LoadMoreWarningsAsync();
        }
    }
}
