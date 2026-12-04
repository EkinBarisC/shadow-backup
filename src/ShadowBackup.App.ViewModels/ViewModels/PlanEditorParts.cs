using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;

using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>One source of the plan being edited, with the service's error about it (empty when none).</summary>
public sealed partial class SourceItem(string path, PlanEditorViewModel editor) : ObservableObject
{
    public string Path { get; } = path;

    /// <summary>The form whose commands the source's buttons run, with the source as their parameter.</summary>
    public PlanEditorViewModel Editor { get; } = editor;

    /// <summary>Why the service refused this source (for example the user cannot read it); empty when it did not.</summary>
    [ObservableProperty]
    public partial string Error { get; set; } = string.Empty;
}

/// <summary>A named set of exclude patterns the user turns on or off as one.</summary>
public sealed partial class ExcludePreset(string key, string title, IReadOnlyList<string> patterns) : ObservableObject
{
    /// <summary>The preset's stable name (<see cref="ExcludePresets"/>).</summary>
    public string Key { get; } = key;

    public string Title { get; } = title;

    public IReadOnlyList<string> Patterns { get; } = patterns;

    /// <summary>The patterns, as shown under the title.</summary>
    public string PatternsText => string.Join("  ", Patterns);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>
/// The exclude presets the Plans form and the setup wizard offer: caches, temporary files, build output,
/// <c>node_modules</c> and the recycle bin. Patterns follow CONTEXT.md "Exclude": one without a drive or a leading
/// separator matches at any depth.
/// </summary>
public static class ExcludePresets
{
    public const string Caches = "Caches";
    public const string Temporary = "Temporary";
    public const string BuildOutput = "BuildOutput";
    public const string NodeModules = "NodeModules";
    public const string RecycleBin = "RecycleBin";

    /// <summary>Each preset's key and patterns, in the order shown.</summary>
    public static IReadOnlyList<(string Key, IReadOnlyList<string> Patterns)> All { get; } =
    [
        (Caches, ["Cache", "Caches", ".cache", "INetCache"]),
        (Temporary, ["*.tmp", "*.temp", "~$*", "AppData\\Local\\Temp"]),
        (BuildOutput, ["bin", "obj", "build", "dist", "target"]),
        (NodeModules, ["node_modules"]),
        (RecycleBin, ["$RECYCLE.BIN"]),
    ];

    /// <summary>Every preset, titled in the user's language, none selected.</summary>
    public static IReadOnlyList<ExcludePreset> Create(IStrings strings)
    {
        ArgumentNullException.ThrowIfNull(strings);
        return [.. All.Select(preset => new ExcludePreset(preset.Key, strings.Text($"Plans_ExcludePreset_{preset.Key}"), preset.Patterns))];
    }
}

/// <summary>What starts a run in the form: every N minutes or hours, daily, or weekly on chosen days.</summary>
public enum TriggerKind
{
    Interval,
    Daily,
    Weekly,
}

/// <summary>The unit of an interval trigger.</summary>
public enum IntervalUnit
{
    Minutes,
    Hours,
}

/// <summary>One day of a weekly trigger, on or off.</summary>
public sealed partial class DayChoice(Weekday day, string title) : ObservableObject
{
    public Weekday Day { get; } = day;

    public string Title { get; } = title;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>One time trigger of the plan being edited (drive-connect is a separate switch).</summary>
public sealed partial class TriggerItem : ObservableObject
{
    public TriggerItem(IStrings strings, PlanEditorViewModel editor)
    {
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(editor);
        Editor = editor;
        KindChoices = [.. System.Enum.GetValues<TriggerKind>().Select(kind => new Choice<TriggerKind>(kind, strings.Text($"Plans_TriggerKind_{kind}")))];
        UnitChoices = [.. System.Enum.GetValues<IntervalUnit>().Select(unit => new Choice<IntervalUnit>(unit, strings.Text($"Plans_IntervalUnit_{unit}")))];
        var culture = System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat;

        // Monday first, as the service's weekdays (ISO).
        Days = [.. Enumerable.Range(1, 7).Select(day => new DayChoice((Weekday)day, culture.GetAbbreviatedDayName((DayOfWeek)(day % 7))))];
        Kind = KindChoices[0];
        Unit = UnitChoices[1];
    }

    /// <summary>The form whose commands the trigger's buttons run, with the trigger as their parameter.</summary>
    public PlanEditorViewModel Editor { get; }

    public IReadOnlyList<Choice<TriggerKind>> KindChoices { get; }

    public IReadOnlyList<Choice<IntervalUnit>> UnitChoices { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInterval), nameof(IsAtTime), nameof(IsWeekly))]
    public partial Choice<TriggerKind> Kind { get; set; }

    /// <summary>For an interval trigger: how many minutes or hours between runs.</summary>
    [ObservableProperty]
    public partial double Every { get; set; } = 1;

    [ObservableProperty]
    public partial Choice<IntervalUnit> Unit { get; set; }

    /// <summary>For a daily or weekly trigger: the local time of day.</summary>
    [ObservableProperty]
    public partial TimeSpan Time { get; set; } = TimeSpan.FromHours(12);

    /// <summary>For a weekly trigger: the days it runs on, Monday first.</summary>
    public IReadOnlyList<DayChoice> Days { get; }

    public bool IsInterval => Kind.Value == TriggerKind.Interval;

    public bool IsAtTime => Kind.Value != TriggerKind.Interval;

    public bool IsWeekly => Kind.Value == TriggerKind.Weekly;

    /// <summary>Selects the choice of <paramref name="kind"/>.</summary>
    public void SetKind(TriggerKind kind) => Kind = KindChoices.First(choice => choice.Value == kind);

    /// <summary>Selects the choice of <paramref name="unit"/>.</summary>
    public void SetUnit(IntervalUnit unit) => Unit = UnitChoices.First(choice => choice.Value == unit);

    /// <summary>The trigger as the service takes it.</summary>
    internal PlanTrigger ToContract()
    {
        var minuteOfDay = (uint)Math.Clamp((int)Time.TotalMinutes, 0, (24 * 60) - 1);
        switch (Kind.Value)
        {
            case TriggerKind.Interval:
                var every = double.IsNaN(Every) ? 0 : Every;
                var span = Unit.Value == IntervalUnit.Hours ? TimeSpan.FromHours(every) : TimeSpan.FromMinutes(every);
                return new PlanTrigger { Interval = new IntervalTrigger { Every = Google.Protobuf.WellKnownTypes.Duration.FromTimeSpan(span) } };
            case TriggerKind.Daily:
                return new PlanTrigger { Daily = new DailyTrigger { MinuteOfDay = minuteOfDay } };
            default:
                var weekly = new WeeklyTrigger { MinuteOfDay = minuteOfDay };
                weekly.Days.AddRange(Days.Where(day => day.IsSelected).Select(day => day.Day));
                return new PlanTrigger { Weekly = weekly };
        }
    }

    /// <summary>The form's item for the service's <paramref name="trigger"/>; <see langword="null"/> for drive-connect.</summary>
    internal static TriggerItem? From(PlanTrigger trigger, IStrings strings, PlanEditorViewModel editor)
    {
        var item = new TriggerItem(strings, editor);
        switch (trigger.KindCase)
        {
            case PlanTrigger.KindOneofCase.Interval:
                var minutes = trigger.Interval.Every.ToTimeSpan().TotalMinutes;
                item.SetKind(TriggerKind.Interval);
                item.SetUnit(minutes % 60 == 0 ? IntervalUnit.Hours : IntervalUnit.Minutes);
                item.Every = minutes % 60 == 0 ? minutes / 60 : minutes;
                return item;
            case PlanTrigger.KindOneofCase.Daily:
                item.SetKind(TriggerKind.Daily);
                item.Time = TimeSpan.FromMinutes(trigger.Daily.MinuteOfDay);
                return item;
            case PlanTrigger.KindOneofCase.Weekly:
                item.SetKind(TriggerKind.Weekly);
                item.Time = TimeSpan.FromMinutes(trigger.Weekly.MinuteOfDay);
                foreach (var day in item.Days)
                {
                    day.IsSelected = trigger.Weekly.Days.Contains(day.Day);
                }

                return item;
            default:
                return null;
        }
    }
}

/// <summary>A registered repository to pick: the one a plan backs up into, or the one the Restore screen shows the snapshots of.</summary>
public sealed record RepositoryChoice(RepositoryInfo Info, string Title)
{
    /// <summary>The repository's ID.</summary>
    public string Id => Info.Id;

    /// <summary>Whether its disk can come and go, so a drive-connect trigger fits it.</summary>
    public bool IsRemovable => Info.DestinationKind == DestinationKind.External;

    public override string ToString() => Title;
}

/// <summary>A list kept in order for the form, replaced as a whole.</summary>
internal static class Collections
{
    public static void ReplaceWith<T>(this ObservableCollection<T> collection, IEnumerable<T> items)
    {
        collection.Clear();
        foreach (var item in items)
        {
            collection.Add(item);
        }
    }
}
