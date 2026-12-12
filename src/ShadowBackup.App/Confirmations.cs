using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>Confirmations as a <see cref="ContentDialog"/> in the main window (<see cref="Owner"/>, set once it exists).</summary>
internal sealed class Confirmations : IConfirmations
{
    /// <summary>The window the dialogs belong to.</summary>
    public Window? Owner { get; set; }

    public async Task<ConfirmationResult> AskAsync(Confirmation confirmation)
    {
        ArgumentNullException.ThrowIfNull(confirmation);
        var owner = Owner ?? throw new InvalidOperationException("The dialog has no window to belong to yet.");
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(new TextBlock { Text = confirmation.Text, TextWrapping = TextWrapping.Wrap, Style = Resource<Style>("AppDialogBodyTextStyle") });
        if (confirmation.Progress is { } progress)
        {
            var bar = new ProgressBar { Maximum = 100, Value = progress };
            AutomationProperties.SetName(bar, confirmation.Title);
            body.Children.Add(bar);
        }

        if (confirmation.Note is { } note)
        {
            body.Children.Add(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Style = Resource<Style>("AppCaptionTextStyle") });
        }

        CheckBox? acknowledgment = null;
        if (confirmation.Acknowledgment is { } acknowledgmentText)
        {
            acknowledgment = new CheckBox { Content = new TextBlock { Text = acknowledgmentText, TextWrapping = TextWrapping.Wrap } };
            body.Children.Add(acknowledgment);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = owner.Content.XamlRoot,
            Style = Resource<Style>("AppDialogStyle"),
            Title = confirmation.Title,
            Content = body,
            PrimaryButtonText = confirmation.Confirm,
            SecondaryButtonText = confirmation.Alternative ?? string.Empty,
            CloseButtonText = confirmation.Cancel,
            DefaultButton = confirmation.Default switch
            {
                ConfirmationChoice.Confirm => ContentDialogButton.Primary,
                ConfirmationChoice.Alternative => ContentDialogButton.Secondary,
                _ => ContentDialogButton.Close,
            },
        };

        // The action stays disabled until the user ticks the acknowledgment.
        if (acknowledgment is not null)
        {
            dialog.IsPrimaryButtonEnabled = false;
            acknowledgment.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
            acknowledgment.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        }

        var choice = await dialog.ShowAsync() switch
        {
            ContentDialogResult.Primary => ConfirmationChoice.Confirm,
            ContentDialogResult.Secondary => ConfirmationChoice.Alternative,
            _ => ConfirmationChoice.Cancel,
        };
        return new ConfirmationResult(choice, acknowledgment?.IsChecked == true);
    }

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];
}
