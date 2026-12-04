using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>A repository's usage in words, and whether its destination is nearly full. Home and Repositories share it.</summary>
public static class UsageText
{
    /// <summary>A destination with less than this share of its space free is nearly full.</summary>
    public const double NearlyFullFreeShare = 0.10;

    /// <summary>Whether the destination has less than <see cref="NearlyFullFreeShare"/> of its space free (unknown space is not).</summary>
    public static bool IsNearlyFull(RepositoryUsage? usage) =>
        usage is { TotalBytes: > 0 } && usage.FreeBytes < usage.TotalBytes * NearlyFullFreeShare;

    /// <summary>"The repository takes 1.2 GB; 40.0 GB free of 100.0 GB", or that it was not measured yet.</summary>
    public static string Summary(IStrings strings, RepositoryUsage? usage)
    {
        ArgumentNullException.ThrowIfNull(strings);
        if (usage?.MeasuredAt is null)
        {
            return strings.Text("Usage_NotMeasured");
        }

        return usage.TotalBytes > 0
            ? strings.Format("Usage_Summary", SizeText.Of(strings, usage.StoredBytes), SizeText.Of(strings, usage.FreeBytes), SizeText.Of(strings, usage.TotalBytes))
            : strings.Format("Usage_Stored", SizeText.Of(strings, usage.StoredBytes));
    }

    /// <summary>
    /// "Your files in it: 3.4 GB" (the logical size of the snapshots the user may see, each content once); "at least"
    /// while the service is still indexing the repository's snapshots, since only the indexed ones are counted.
    /// </summary>
    public static string Logical(IStrings strings, RepositoryUsage? usage)
    {
        ArgumentNullException.ThrowIfNull(strings);
        if (usage?.MeasuredAt is null)
        {
            return string.Empty;
        }

        return strings.Format(usage.IndexBuilding ? "Usage_LogicalIndexing" : "Usage_Logical", SizeText.Of(strings, usage.LogicalBytes));
    }
}
