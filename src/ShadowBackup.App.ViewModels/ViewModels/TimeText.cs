using System.Globalization;

using Google.Protobuf.WellKnownTypes;

namespace ShadowBackup.App.ViewModels;

/// <summary>Times as every screen shows them: in the user's time zone and culture.</summary>
public static class TimeText
{
    /// <summary>A date and time already in the user's zone ("12/4/2026 3:05 PM").</summary>
    public static string DateTime(DateTimeOffset localTime) => localTime.ToString("g", CultureInfo.CurrentCulture);

    /// <summary>A month and year already in the user's zone ("December 2026").</summary>
    public static string MonthYear(DateTimeOffset localTime) => localTime.ToString("Y", CultureInfo.CurrentCulture);

    /// <summary>A time of day already in the user's zone ("3:05 PM").</summary>
    public static string TimeOfDay(DateTimeOffset localTime) => localTime.ToString("t", CultureInfo.CurrentCulture);

    /// <summary>A time the service sent, as a date and time in <paramref name="zone"/>.</summary>
    public static string Local(Timestamp time, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(time);
        return Local(time.ToDateTimeOffset(), zone);
    }

    /// <summary>A time, as a date and time in <paramref name="zone"/>.</summary>
    public static string Local(DateTimeOffset time, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return DateTime(TimeZoneInfo.ConvertTime(time, zone));
    }
}
