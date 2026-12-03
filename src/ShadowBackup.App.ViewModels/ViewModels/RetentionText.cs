using ShadowBackup.App.Shell;

namespace ShadowBackup.App.ViewModels;

/// <summary>A retention policy in plain language: which snapshots it keeps.</summary>
public static class RetentionText
{
    /// <summary>
    /// "Keeps the last 3 snapshots, one an hour for the last 24 hours, ... and one a year forever." Each count is a number
    /// of periods; <see cref="double.NaN"/> keeps without limit and 0 turns the rule off.
    /// </summary>
    public static string Summary(IStrings strings, double last, double hourly, double daily, double weekly, double monthly, double yearly)
    {
        ArgumentNullException.ThrowIfNull(strings);
        var parts = new List<string>();
        Add(parts, strings, "Last", last);
        Add(parts, strings, "Hourly", hourly);
        Add(parts, strings, "Daily", daily);
        Add(parts, strings, "Weekly", weekly);
        Add(parts, strings, "Monthly", monthly);
        Add(parts, strings, "Yearly", yearly);
        return parts.Count switch
        {
            0 => strings.Text("Retention_KeepsNothing"),
            1 => strings.Format("Retention_Keeps", parts[0]),
            _ => strings.Format("Retention_Keeps", strings.Format("List_Last", string.Join(strings.Text("List_Separator"), parts[..^1]), parts[^1])),
        };
    }

    private static void Add(List<string> parts, IStrings strings, string rule, double count)
    {
        if (double.IsNaN(count))
        {
            parts.Add(strings.Text($"Retention_{rule}_Forever"));
        }
        else if (count >= 1)
        {
            var whole = (long)count;
            parts.Add(strings.Format(whole == 1 ? $"Retention_{rule}_One" : $"Retention_{rule}_Many", whole));
        }
    }
}
