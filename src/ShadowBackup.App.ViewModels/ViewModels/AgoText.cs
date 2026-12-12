using ShadowBackup.App.Shell;

namespace ShadowBackup.App.ViewModels;

/// <summary>How long ago something was, as Home's hero says it: "just now", "12 min ago", "1 h 28 min ago", "2 days ago".</summary>
internal static class AgoText
{
    /// <summary><paramref name="age"/> in words; a negative age (the clocks disagree) is "just now".</summary>
    internal static string Of(IStrings strings, TimeSpan age) => age switch
    {
        _ when age < TimeSpan.FromMinutes(1) => strings.Text("Home_Ago_JustNow"),
        _ when age < TimeSpan.FromHours(1) => strings.Format("Home_Ago_Minutes", age.Minutes),
        _ when age < TimeSpan.FromDays(1) && age.Minutes == 0 => strings.Format("Home_Ago_Hours", age.Hours),
        _ when age < TimeSpan.FromDays(1) => strings.Format("Home_Ago_HoursMinutes", age.Hours, age.Minutes),
        _ when age < TimeSpan.FromDays(2) => strings.Text("Home_Ago_OneDay"),
        _ => strings.Format("Home_Ago_Days", (int)age.TotalDays),
    };
}
