using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>One run of the history list, in words.</summary>
public sealed record RunRow
{
    public RunRow(RunInfo run, IStrings strings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(run);
        Info = run;
        Id = run.Id;
        Kind = RunText.Kind(strings, run.Kind);
        Plan = RunText.Plan(strings, run);
        Trigger = RunText.Trigger(strings, run.Trigger);
        Outcome = RunText.Outcome(strings, run.Status);
        Tone = ToneOf(run.Status);
        StartedAt = RunText.StartedAt(run);
        Duration = RunText.Duration(strings, run, now);
        Summary = RunText.Summary(strings, run);
        Explanation = RunText.Explanation(strings, run);
    }

    /// <summary>The run as the service reported it.</summary>
    public RunInfo Info { get; }

    public string Id { get; }

    public string Kind { get; }

    public string Plan { get; }

    public string Trigger { get; }

    public string Outcome { get; }

    /// <summary>The colour family the outcome is shown in; the outcome text always says it too.</summary>
    public RunTone Tone { get; }

    public string StartedAt { get; }

    public string Duration { get; }

    public string Summary { get; }

    /// <summary>Why the run looks the way it does (Skipped, Interrupted, retention, maintenance); empty for others.</summary>
    public string Explanation { get; }

    public bool IsRunning => Info.Status == RunStatus.Running;

    private static RunTone ToneOf(RunStatus status) => status switch
    {
        RunStatus.Running => RunTone.Running,
        RunStatus.Succeeded => RunTone.Success,
        RunStatus.CompletedWithWarnings => RunTone.Warning,
        RunStatus.Failed or RunStatus.Interrupted => RunTone.Error,
        _ => RunTone.Neutral,
    };
}

/// <summary>How a run's outcome is coloured: success, warning, error, in progress, or neutral (skipped, cancelled).</summary>
public enum RunTone
{
    Neutral,
    Running,
    Success,
    Warning,
    Error,
}
