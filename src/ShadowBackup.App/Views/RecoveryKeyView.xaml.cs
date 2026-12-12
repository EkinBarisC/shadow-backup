using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

/// <summary>A recovery key shown once (<see cref="RecoveryKeyViewModel"/>); its host supplies the key and the Done button.</summary>
public sealed partial class RecoveryKeyView : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(RecoveryKeyViewModel), typeof(RecoveryKeyView), new PropertyMetadata(null));

    public RecoveryKeyView() => InitializeComponent();

    /// <summary>The key shown; <see langword="null"/> while none is.</summary>
    public RecoveryKeyViewModel? ViewModel
    {
        get => (RecoveryKeyViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }
}
