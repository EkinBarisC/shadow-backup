using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>Confirmations as a <see cref="ContentDialog"/> in the main window (<see cref="Owner"/>, set once it exists).</summary>
internal sealed class Confirmations : IConfirmations
{
    /// <summary>The window the dialogs belong to.</summary>
    public Window? Owner { get; set; }

    public async Task<bool> ConfirmAsync(string title, string text, string confirm, string cancel)
    {
        var owner = Owner ?? throw new InvalidOperationException("The dialog has no window to belong to yet.");
        var dialog = new ContentDialog
        {
            XamlRoot = owner.Content.XamlRoot,
            Style = (Style)Application.Current.Resources["AppDialogStyle"],
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["AppDialogBodyTextStyle"] },
            PrimaryButtonText = confirm,
            CloseButtonText = cancel,
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
