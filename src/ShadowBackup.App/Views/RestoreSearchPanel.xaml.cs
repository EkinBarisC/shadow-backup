using System.ComponentModel;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using ShadowBackup.App.ViewModels;

using Windows.System;

namespace ShadowBackup.App.Views;

/// <summary>
/// The search panel of the Restore screen. Its filter selections are kept in step with <see cref="RestoreSearch"/> here
/// (as on the Restore page, no two-way binding to records); Enter in the query searches; opening a result raises
/// <see cref="ResultOpened"/> so the page can show the browser.
/// </summary>
public sealed partial class RestoreSearchPanel : UserControl
{
    private bool _syncing;

    public RestoreSearchPanel()
    {
        ViewModel = App.Services.GetRequiredService<RestoreViewModel>().Search;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ViewModel.PropertyChanged += OnViewModelChanged;
            SyncSelections();
        };
        Unloaded += (_, _) => ViewModel.PropertyChanged -= OnViewModelChanged;
    }

    /// <summary>A result was opened in the browser.</summary>
    public event EventHandler? ResultOpened;

    public RestoreSearch ViewModel { get; }

    /// <summary>Puts the keyboard in the query, as the page switches to Search.</summary>
    public void FocusQuery() => QueryBox.Focus(FocusState.Programmatic);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RestoreSearch.SelectedRepository) or nameof(RestoreSearch.SelectedPlan) or nameof(RestoreSearch.SelectedType))
        {
            SyncSelections();
        }
    }

    private void SyncSelections()
    {
        _syncing = true;
        try
        {
            RepositoryBox.SelectedItem = ViewModel.SelectedRepository;
            PlanBox.SelectedItem = ViewModel.SelectedPlan;
            TypeBox.SelectedItem = ViewModel.SelectedType;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnRepositoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && RepositoryBox.SelectedItem is SearchScopeChoice choice)
        {
            ViewModel.SelectedRepository = choice;
        }
    }

    private void OnPlanChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && PlanBox.SelectedItem is SearchScopeChoice choice)
        {
            ViewModel.SelectedPlan = choice;
        }
    }

    private void OnTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && TypeBox.SelectedItem is EntryTypeChoice choice)
        {
            ViewModel.SelectedType = choice;
        }
    }

    private void OnFromChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args) => ViewModel.From = args.NewDate;

    private void OnToChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args) => ViewModel.To = args.NewDate;

    private void OnQueryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            ViewModel.SearchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void OnResultClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SearchResult result)
        {
            ResultOpened?.Invoke(this, EventArgs.Empty);
            await ViewModel.OpenCommand.ExecuteAsync(result);
        }
    }

    private async void OnSnapshotClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SearchResultSnapshot snapshot)
        {
            ResultOpened?.Invoke(this, EventArgs.Empty);
            await ViewModel.OpenSnapshotCommand.ExecuteAsync(snapshot);
        }
    }
}
