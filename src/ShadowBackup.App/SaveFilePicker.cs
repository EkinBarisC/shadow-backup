using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// "Save as" through the Windows App SDK picker, owned by the main window (<see cref="Owner"/>, set once it exists). This
/// picker takes the window's ID instead of a WinRT window handle, so it works unpackaged and elevated.
/// </summary>
internal sealed class SaveFilePicker(IStrings strings) : ISaveFilePicker
{
    /// <summary>The window the picker belongs to.</summary>
    public Window? Owner { get; set; }

    public async Task<string?> PickSaveFileAsync(string suggestedFileName)
    {
        var owner = Owner ?? throw new InvalidOperationException("The picker has no window to belong to yet.");
        var picker = new FileSavePicker(owner.AppWindow.Id)
        {
            SuggestedFileName = Path.GetFileNameWithoutExtension(suggestedFileName),
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
        };
        var extension = Path.GetExtension(suggestedFileName);
        picker.FileTypeChoices.Add(strings.Format("SaveFilePicker_FileType", extension), [extension]);
        var result = await picker.PickSaveFileAsync();
        return result?.Path;
    }
}
