namespace ShadowBackup.Storage;

/// <summary>Rules for object names: relative, '/'-separated, no empty, '.' or '..' segments, no backslashes.</summary>
public static class StorageName
{
    /// <summary>Throws <see cref="ArgumentException"/> if <paramref name="name"/> is not a valid object name.</summary>
    public static void Validate(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Contains('\\', StringComparison.Ordinal) || name.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException($"Object name '{name}' must use '/' separators and no drive or stream syntax.", nameof(name));
        }

        foreach (var segment in name.Split('/'))
        {
            if (segment is "" or "." or "..")
            {
                throw new ArgumentException($"Object name '{name}' has an empty, '.' or '..' segment.", nameof(name));
            }
        }
    }
}
