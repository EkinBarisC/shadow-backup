namespace Vss.Net;

/// <summary>
/// The sets a requester name has started and not yet deleted: one empty marker file per set, named by its ID, so
/// concurrent writers never rewrite a shared file. A set still recorded after its requester is gone is an orphan.
/// </summary>
internal sealed class SetJournal(string directory)
{
    private const string Extension = ".vssset";

    public void Record(Guid setId)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(PathOf(setId), []);
    }

    public void Remove(Guid setId) => File.Delete(PathOf(setId));

    public IReadOnlyList<Guid> List()
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return
        [
            .. Directory.EnumerateFiles(directory, "*" + Extension)
                .Select(file => Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty),
        ];
    }

    private string PathOf(Guid setId) => Path.Combine(directory, setId.ToString("D") + Extension);
}
