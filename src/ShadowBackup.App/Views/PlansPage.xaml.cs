using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

using ShadowBackup.App.Shell;
using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

public sealed partial class PlansPage : Page
{
    public PlansPage()
    {
        ViewModel = App.Services.GetRequiredService<PlansViewModel>();
        Strings = App.Services.GetRequiredService<IStrings>();
        InitializeComponent();
    }

    public PlansViewModel ViewModel { get; }

    private IStrings Strings { get; }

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
        _ = ViewModel.RefreshAsync();
    }

    private static T? ItemOf<T>(object sender) where T : class => (sender as FrameworkElement)?.DataContext as T;

    private void OnRefresh(object sender, RoutedEventArgs e) => _ = ViewModel.RefreshAsync();

    private void OnNewPlan(object sender, RoutedEventArgs e) => _ = ViewModel.NewPlanAsync();

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (ItemOf<PlanItem>(sender) is { } plan)
        {
            _ = ViewModel.EditAsync(plan);
        }
    }

    private void OnRunNow(object sender, RoutedEventArgs e)
    {
        if (ItemOf<PlanItem>(sender) is { } plan)
        {
            _ = ViewModel.RunNowAsync(plan);
        }
    }

    private void OnPause(object sender, RoutedEventArgs e)
    {
        if (ItemOf<PlanItem>(sender) is { } plan)
        {
            _ = ViewModel.PauseAsync(plan);
        }
    }

    private void OnResume(object sender, RoutedEventArgs e)
    {
        if (ItemOf<PlanItem>(sender) is { } plan)
        {
            _ = ViewModel.ResumeAsync(plan);
        }
    }

    private void OnRecentRuns(object sender, RoutedEventArgs e)
    {
        if (ItemOf<PlanItem>(sender) is { } plan)
        {
            _ = ViewModel.ShowRecentRunsAsync(plan);
        }
    }

    private void OnCloseRecentRuns(object sender, RoutedEventArgs e) => ViewModel.CloseRecentRuns();

    /// <summary>Asks before deleting, saying that the plan's snapshots stay in the repository.</summary>
    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (ItemOf<PlanItem>(sender) is not { } plan)
        {
            return;
        }

        ViewModel.RequestDelete(plan);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Strings.Text("Plans_DeleteTitle"),
            Content = new TextBlock { Text = ViewModel.DeleteConfirmation, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Strings.Text("Plans_DeleteConfirm"),
            CloseButtonText = Strings.Text("Plans_DeleteCancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.ConfirmDeleteAsync();
        }
        else
        {
            ViewModel.CancelDelete();
        }
    }

    private void OnAddSource(object sender, RoutedEventArgs e) => _ = ViewModel.Editor?.AddSourceAsync();

    private void OnRemoveSource(object sender, RoutedEventArgs e)
    {
        if (ItemOf<SourceItem>(sender) is { } source)
        {
            ViewModel.Editor?.RemoveSource(source);
        }
    }

    private void OnRepositoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel.Editor is { } editor && RepositoryChoice.SelectedItem is RepositoryChoice choice && choice != editor.SelectedRepository)
        {
            editor.SelectedRepository = choice;
        }
    }

    private void OnAddTrigger(object sender, RoutedEventArgs e) => ViewModel.Editor?.AddTrigger();

    private void OnRemoveTrigger(object sender, RoutedEventArgs e)
    {
        if (ItemOf<TriggerItem>(sender) is { } trigger)
        {
            ViewModel.Editor?.RemoveTrigger(trigger);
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

    private void OnSave(object sender, RoutedEventArgs e) => _ = ViewModel.SaveEditorAsync();

    private void OnCancel(object sender, RoutedEventArgs e) => ViewModel.CloseEditor();
}
