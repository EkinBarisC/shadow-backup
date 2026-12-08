using Microsoft.EntityFrameworkCore;

namespace ShadowBackup.Service.State;

/// <summary>
/// A yes/no setting of the service's (a <see cref="SettingRecord"/> whose value is "true" or "false"): read with its
/// default when it has no row, and written by adding or changing its row.
/// </summary>
/// <param name="Key">Its <see cref="SettingRecord.Key"/>.</param>
/// <param name="Default">Its value while it has no row (or a value that is neither "true" nor "false").</param>
internal sealed record SettingFlag(string Key, bool Default)
{
    /// <summary>Whether the service checks for updates (ADR 0017); on by default.</summary>
    public static SettingFlag UpdateCheckEnabled { get; } = new("update_check_enabled", Default: true);

    public async Task<bool> ReadAsync(StateDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var value = await db.Settings.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Value).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return value switch
        {
            "true" => true,
            "false" => false,
            _ => Default,
        };
    }

    /// <summary>Sets it to <paramref name="value"/> in <paramref name="db"/>; the caller saves the changes.</summary>
    public void Set(StateDbContext db, bool value)
    {
        ArgumentNullException.ThrowIfNull(db);
        var text = value ? "true" : "false";
        if (db.Settings.Find(Key) is { } setting)
        {
            setting.Value = text;
        }
        else
        {
            db.Settings.Add(new SettingRecord { Key = Key, Value = text });
        }
    }
}
