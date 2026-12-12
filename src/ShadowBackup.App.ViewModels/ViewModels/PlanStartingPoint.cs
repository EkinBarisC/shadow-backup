using CommunityToolkit.Mvvm.ComponentModel;

using ShadowBackup.App.Shell;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// A ready-made starting point the Plans screen offers while there is no plan: a suggested folder backed up every day,
/// or a folder of the user's choice backed up every hour. Choosing one opens the plan editor filled in; nothing is saved
/// until the user saves it there.
/// </summary>
public sealed partial class PlanStartingPoint : ObservableObject
{
    private PlanStartingPoint(PlansViewModel actions, string? path, string title, string description, string note)
    {
        Actions = actions;
        Path = path;
        Title = title;
        Description = description;
        Note = note;
    }

    /// <summary>The screen whose command the card runs, with the starting point as its parameter.</summary>
    public PlansViewModel Actions { get; }

    /// <summary>The folder it backs up; <see langword="null"/> when the user picks it on choosing.</summary>
    public string? Path { get; }

    public string Title { get; }

    /// <summary>When it backs up and what it keeps.</summary>
    public string Description { get; }

    /// <summary>The folder's size on this PC once measured, or why there is none.</summary>
    [ObservableProperty]
    public partial string Note { get; internal set; }

    /// <summary>Whether it backs up every hour (a folder that changes often) rather than every day.</summary>
    internal bool IsHourly => Path is null;

    /// <summary>A suggested folder, backed up every day at noon.</summary>
    internal static PlanStartingPoint Daily(PlansViewModel actions, IStrings strings, string path) =>
        new(actions, path, SourceSuggestions.TitleOf(path), strings.Text("Plans_StartingPoint_Daily"), string.Empty);

    /// <summary>A folder the user picks, backed up every hour.</summary>
    internal static PlanStartingPoint Hourly(PlansViewModel actions, IStrings strings) =>
        new(actions, null, strings.Text("Plans_StartingPoint_Hourly_Title"), strings.Text("Plans_StartingPoint_Hourly"), strings.Text("Plans_StartingPoint_Hourly_Note"));

    /// <summary>Fills a new plan's form with <paramref name="folder"/>, this starting point's schedule and what it keeps.</summary>
    internal void Fill(PlanEditorViewModel editor, string folder)
    {
        editor.Name = SourceSuggestions.TitleOf(folder);
        editor.AddSource(folder);
        var trigger = editor.AddTrigger();
        editor.KeepLast = 0;
        editor.KeepWeekly = 0;
        editor.KeepMonthly = 0;
        editor.KeepYearly = 0;
        if (IsHourly)
        {
            trigger.SetKind(TriggerKind.Interval);
            trigger.Every = 1;
            trigger.SetUnit(IntervalUnit.Hours);
            editor.KeepHourly = 48;
            editor.KeepDaily = 30;
        }
        else
        {
            // AddTrigger's own: every day at 12:00.
            editor.KeepHourly = 0;
            editor.KeepDaily = 14;
            editor.KeepWeekly = 8;
            editor.KeepMonthly = 12;
        }
    }
}
