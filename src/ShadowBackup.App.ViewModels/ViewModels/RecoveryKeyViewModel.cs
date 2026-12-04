using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// A recovery key shown exactly once, large, with "copy", "save to file" and "print". The service hands a key out only
/// when it is made (a new repository, a new recovery key) and never again, so whoever shows this drops it when the user
/// closes it. The setup wizard reuses it (and adds its retype check on top).
/// </summary>
public sealed partial class RecoveryKeyViewModel : ObservableObject
{
    private readonly IStrings _strings;
    private readonly IClipboard _clipboard;
    private readonly IPickers _saveFilePicker;
    private readonly IPrinter _printer;

    /// <param name="repositoryName">The repository the key unlocks.</param>
    /// <param name="key">The key in display form, as the service sent it.</param>
    /// <param name="isNewRepository">Whether it is a new repository's first key (else it replaces an old one).</param>
    /// <param name="strings">The app's text.</param>
    /// <param name="clipboard">For "copy".</param>
    /// <param name="saveFilePicker">For "save to file".</param>
    /// <param name="printer">For "print".</param>
    public RecoveryKeyViewModel(
        string repositoryName, string key, bool isNewRepository, IStrings strings, IClipboard clipboard, IPickers saveFilePicker, IPrinter printer)
    {
        ArgumentNullException.ThrowIfNull(repositoryName);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(saveFilePicker);
        ArgumentNullException.ThrowIfNull(printer);
        RepositoryName = repositoryName;
        Key = key;
        _strings = strings;
        _clipboard = clipboard;
        _saveFilePicker = saveFilePicker;
        _printer = printer;
        Explanation = strings.Format(isNewRepository ? "RecoveryKey_Explanation_New" : "RecoveryKey_Explanation_Replaced", repositoryName);
    }

    public string RepositoryName { get; }

    /// <summary>The key, in the groups the user types it back in.</summary>
    public string Key { get; }

    /// <summary>What the key is for, and that it is shown only now.</summary>
    public string Explanation { get; }

    /// <summary>What the last copy, save or print did; empty before any.</summary>
    [ObservableProperty]
    public partial string Status { get; private set; } = string.Empty;

    /// <summary>Whether the user copied, saved or printed it at least once.</summary>
    [ObservableProperty]
    public partial bool IsKept { get; private set; }

    /// <summary>Puts the key on the clipboard.</summary>
    [RelayCommand]
    public void Copy()
    {
        _clipboard.SetText(Key);
        Kept(_strings.Text("RecoveryKey_Copied"));
    }

    /// <summary>Saves the key, with what it unlocks, to a text file the user picks.</summary>
    [RelayCommand]
    public async Task SaveAsync()
    {
        var path = await _saveFilePicker.PickSaveFileAsync(_strings.Format("RecoveryKey_FileName", RepositoryName)).ConfigureAwait(true);
        if (path is null)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(path, Document()).ConfigureAwait(true);
            Kept(_strings.Format("RecoveryKey_Saved", path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = _strings.Format("RecoveryKey_SaveFailed", path, ex.Message);
        }
    }

    /// <summary>Prints the key, with what it unlocks.</summary>
    [RelayCommand]
    public async Task PrintAsync()
    {
        if (await _printer.PrintAsync(_strings.Format("RecoveryKey_FileName", RepositoryName), Document()).ConfigureAwait(true))
        {
            Kept(_strings.Text("RecoveryKey_Printed"));
        }
    }

    /// <summary>The key as a document: what it unlocks and how to use it.</summary>
    private string Document() => _strings.Format("RecoveryKey_Document", RepositoryName, Key);

    private void Kept(string status)
    {
        Status = status;
        IsKept = true;
    }
}
