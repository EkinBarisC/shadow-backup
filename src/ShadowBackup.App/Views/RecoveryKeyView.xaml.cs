using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using ShadowBackup.App.ViewModels;

namespace ShadowBackup.App.Views;

/// <summary>A recovery key shown once (<see cref="RecoveryKeyViewModel"/>); its host supplies the key and the Done button.</summary>
public sealed partial class RecoveryKeyView : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(RecoveryKeyViewModel), typeof(RecoveryKeyView), new PropertyMetadata(null));

    public static readonly DependencyProperty IsWizardLayoutProperty =
        DependencyProperty.Register(nameof(IsWizardLayout), typeof(bool), typeof(RecoveryKeyView), new PropertyMetadata(false));

    public RecoveryKeyView() => InitializeComponent();

    /// <summary>The key shown; <see langword="null"/> while none is.</summary>
    public RecoveryKeyViewModel? ViewModel
    {
        get => (RecoveryKeyViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary>The setup wizard's layout: the groups as tiles with the one to type back marked, and no explanation (the step says it).</summary>
    public bool IsWizardLayout
    {
        get => (bool)GetValue(IsWizardLayoutProperty);
        set => SetValue(IsWizardLayoutProperty, value);
    }
}
