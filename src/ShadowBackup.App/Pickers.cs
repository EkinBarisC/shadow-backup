using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App;

/// <summary>
/// Folder and file pickers through the Windows App SDK, owned by the main window (<see cref="Owner"/>, set once it
/// exists). These pickers take the window's ID instead of a WinRT window handle, so they work unpackaged and elevated.
/// </summary>
internal sealed class Pickers : IPickers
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

    private Window OwnerWindow() => Owner ?? throw new InvalidOperationException("The picker has no window to belong to yet.");
}
