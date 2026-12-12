using System.ComponentModel;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using ShadowBackup.App.ViewModels;

using Windows.System;

namespace ShadowBackup.App.Views;

/// <summary>
/// The Restore screen's view. Selections the ViewModel owns (repository, plan, snapshot, conflict policy, focused tree
/// row) are kept in step both ways here, and the tree's keys are mapped to <see cref="SnapshotTree"/> commands.
/// </summary>
public sealed partial class RestorePage : Page
{
    private bool _syncing;

    public RestorePage()
    {
        ViewModel = App.Services.GetRequiredService<RestoreViewModel>();
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ViewModel.PropertyChanged += OnViewModelChanged;
            ViewModel.Tree.PropertyChanged += OnTreeChanged;
            SyncSelections();
        };
        Unloaded += (_, _) =>
        {
            ViewModel.PropertyChanged -= OnViewModelChanged;
            ViewModel.Tree.PropertyChanged -= OnTreeChanged;
        };
    }

    public RestoreViewModel ViewModel { get; }

    public static Thickness Indent(int depth) => new(depth * 20, 0, 0, 0);

    public static int Level(int depth) => depth + 1;

    public static bool Not(bool value) => !value;

    public static Visibility HiddenIf(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>A chevron pointing down for an open folder, right for a closed one.</summary>
    public static string Chevron(bool expanded) => expanded ? "" : "";

    /// <summary>A folder or a document icon.</summary>
    public static string EntryGlyph(bool folder) => folder ? "\uE8B7" : "\uE8A5";

    /// <summary>How far the restore is, as the user's language writes a percent ("46%", "%46").</summary>
    public static string Percent(double progress) => progress.ToString("P0", System.Globalization.CultureInfo.CurrentCulture);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RestoreViewModel.SelectedRepository) or nameof(RestoreViewModel.SelectedPlan)
            or nameof(RestoreViewModel.SelectedSnapshot) or nameof(RestoreViewModel.SelectedConflict))
        {
            SyncSelections();
        }
    }

    private void OnTreeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SnapshotTree.FocusedRow))
        {
            return;
        }

        var index = ViewModel.Tree.FocusedRow is { } row ? ViewModel.Tree.Rows.IndexOf(row) : -1;
        if (index < 0)
        {
            return;
        }

        _syncing = true;
        try
        {
            TreeItems.Select(index);
            TreeItems.StartBringItemIntoView(index, new BringIntoViewOptions());
            MoveKeyboardFocusTo(index);
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>
    /// While the keyboard is in the tree, puts it on row <paramref name="index"/>'s container, so the focus visual and
    /// Narrator follow the focused row (selecting an item does not move keyboard focus by itself).
    /// </summary>
    private void MoveKeyboardFocusTo(int index)
    {
        if (XamlRoot is null || FocusManager.GetFocusedElement(XamlRoot) is not DependencyObject focused || !IsInside(focused, TreeItems))
        {
            return;
        }

        if (FindDescendant<ItemsRepeater>(TreeItems) is { } repeater && repeater.GetOrCreateElement(index) is { } container)
        {
            container.Focus(FocusState.Keyboard);
        }
    }

    private static bool IsInside(DependencyObject element, DependencyObject ancestor)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    private static T? FindDescendant<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
            {
                return found;
            }

            if (FindDescendant<T>(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    private void SyncSelections()
    {
        _syncing = true;
        try
        {
            RepositoryBox.SelectedItem = ViewModel.SelectedRepository;
            PlanBox.SelectedItem = ViewModel.SelectedPlan;
            TimelineList.SelectedItem = ViewModel.SelectedSnapshot;
            ConflictBox.SelectedItem = ViewModel.SelectedConflict;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnRepositoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && RepositoryBox.SelectedItem is RepositoryChoice repository)
        {
            ViewModel.SelectedRepository = repository;
        }
    }

    private void OnPlanChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && PlanBox.SelectedItem is PlanChoice plan)
        {
            ViewModel.SelectedPlan = plan;
        }
    }

    private void OnSnapshotChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && TimelineList.SelectedItem is TimelineSnapshot snapshot)
        {
            ViewModel.SelectedSnapshot = snapshot;
        }
    }

    private void OnConflictChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && ConflictBox.SelectedItem is ConflictChoice choice)
        {
            ViewModel.SelectedConflict = choice;
        }
    }

    private void OnTreeSelectionChanged(ItemsView sender, ItemsViewSelectionChangedEventArgs args)
    {
        if (!_syncing && sender.SelectedItem is TreeRow row)
        {
            ViewModel.Tree.FocusedRow = row;
        }
    }

    /// <summary>The keys of a tree, as SnapshotTree commands.</summary>
    private void OnTreeKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var tree = ViewModel.Tree;
        System.Windows.Input.ICommand? command = e.Key switch
        {
            VirtualKey.Right => tree.ExpandCommand,
            VirtualKey.Left => tree.CollapseCommand,
            VirtualKey.Up => tree.MoveUpCommand,
            VirtualKey.Down => tree.MoveDownCommand,
            VirtualKey.Home => tree.MoveToFirstCommand,
            VirtualKey.End => tree.MoveToLastCommand,
            VirtualKey.Space => tree.ToggleCheckedCommand,
            VirtualKey.Enter when tree.FocusedRow is { IsMore: true } => tree.LoadMoreCommand,
            VirtualKey.Enter => tree.ToggleExpandedCommand,
            _ => null,
        };
        if (command is not null)
        {
            command.Execute(null);
            e.Handled = true;
        }
    }

    private void OnExpandClick(object sender, RoutedEventArgs e) => ViewModel.Tree.ToggleExpandedCommand.Execute(RowOf(sender));

    private void OnCheckClick(object sender, RoutedEventArgs e) => ViewModel.Tree.ToggleCheckedCommand.Execute(RowOf(sender));

    private void OnLoadMoreClick(object sender, RoutedEventArgs e) => ViewModel.Tree.LoadMoreCommand.Execute(RowOf(sender));

    /// <summary>Shows Browse or Search, as the segmented control in the header says.</summary>
    private void OnModeChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var searching = sender.SelectedItem == SearchMode;
        BrowseView.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        SearchView.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        if (searching)
        {
            SearchView.FocusQuery();
        }
    }

    private void OnSearchResultOpened(object? sender, EventArgs e)
    {
        BrowseMode.IsSelected = true;
        TreeItems.Focus(FocusState.Programmatic);
    }

    private static TreeRow? RowOf(object sender) => (sender as FrameworkElement)?.Tag as TreeRow;
}
