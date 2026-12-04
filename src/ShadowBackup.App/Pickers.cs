using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// Folder, file and "save as" pickers through the Windows App SDK, owned by the main window (<see cref="Owner"/>, set
/// once it exists). These pickers take the window's ID instead of a WinRT window handle, so they work unpackaged and elevated.
/// </summary>
internal sealed class Pickers(IStrings strings) : IPickers
{
    /// <summary>The window the pickers belong to.</summary>
    public Window? Owner { get; set; }

    public async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker(OwnerWindow().AppWindow.Id) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        var result = await picker.PickSingleFolderAsync();
        return result?.Path;
    }

    public async Task<string?> PickFileAsync()
    {
        var picker = new FileOpenPicker(OwnerWindow().AppWindow.Id) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        var result = await picker.PickSingleFileAsync();
        return result?.Path;
    }

    public async Task<string?> PickSaveFileAsync(string suggestedFileName)
    {
        var picker = new FileSavePicker(OwnerWindow().AppWindow.Id)
        {
            SuggestedFileName = Path.GetFileNameWithoutExtension(suggestedFileName),
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
        };
        var extension = Path.GetExtension(suggestedFileName);
        picker.FileTypeChoices.Add(strings.Format("SaveFilePicker_FileType", extension), [extension]);
        var result = await picker.PickSaveFileAsync();
        return result?.Path;
    }

    private Window OwnerWindow() => Owner ?? throw new InvalidOperationException("The picker has no window to belong to yet.");
}
