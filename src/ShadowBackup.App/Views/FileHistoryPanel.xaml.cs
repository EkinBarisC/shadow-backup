using System.ComponentModel;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

/// <summary>
/// File history's view. The list's selection is kept in step with <see cref="FileHistory.SelectedVersion"/>, which the
/// restore and open commands act on.
/// </summary>
public sealed partial class FileHistoryPanel : UserControl
{
    private bool _syncing;

    public FileHistoryPanel()
    {
        ViewModel = App.Services.GetRequiredService<RestoreViewModel>();
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ViewModel.History.PropertyChanged += OnHistoryChanged;
            SyncSelection();
        };
        Unloaded += (_, _) => ViewModel.History.PropertyChanged -= OnHistoryChanged;
    }

    public RestoreViewModel ViewModel { get; }

    /// <summary>Size and how many snapshots hold the version, on one line.</summary>
    public static string Details(string size, string snapshots) => $"{size} · {snapshots}";

    private void OnHistoryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileHistory.SelectedVersion))
        {
            SyncSelection();
        }
    }

    private void SyncSelection()
    {
        _syncing = true;
        try
        {
            VersionList.SelectedItem = ViewModel.History.SelectedVersion;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnVersionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing)
        {
            ViewModel.History.SelectedVersion = VersionList.SelectedItem as FileVersionItem;
        }
    }
}
