using System.Security.Principal;

using ShadowBackup.Service.State;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>Run history planted in a running service's state database, as earlier runs (or another account's) left it.</summary>
internal static class RunHistory
{
    public static readonly DateTimeOffset Monday = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    public static readonly Guid LaptopId = Guid.NewGuid();

    public static readonly Guid NasId = Guid.NewGuid();

    public static string Me { get; } = WindowsIdentity.GetCurrent().User!.Value;

    public static RunRecord Run(
        DateTimeOffset startedAt,
        (Guid Id, string Name)? plan = null,
        bool nas = false,
        RunKindValue kind = RunKindValue.Backup,
        RunStatusValue status = RunStatusValue.Succeeded,
        string trigger = "manual",
        string? error = null,
        TimeSpan? duration = null) => new()
        {
            Id = Guid.NewGuid(),
            Kind = kind,
            Status = status,
            Trigger = trigger,
            OwnerSid = Me,
            RepositoryId = nas ? NasId : LaptopId,
            RepositoryName = nas ? "nas" : "laptop",
            PlanId = plan?.Id,
            PlanName = plan?.Name,
            StartedAt = startedAt,
            EndedAt = startedAt + (duration ?? TimeSpan.FromMinutes(5)),
            Error = error,
        };

    public static async Task PlantAsync(ServiceTestHost service, params RunRecord[] runs)
    {
        await using var db = StateDatabase.Open(service.DataDirectory);
        db.Runs.AddRange(runs);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Plants <paramref name="warnings"/> as <paramref name="run"/>'s, in order (it must be planted already).</summary>
    public static Task PlantWarningsAsync(ServiceTestHost service, RunRecord run, params (string Path, string Message)[] warnings) =>
        PlantWarningsAsync(service, run, [.. warnings.Select(w => (w.Path, w.Message, (string?)null, Array.Empty<string>()))]);

    /// <summary>Plants coded <paramref name="warnings"/> (a <see langword="null"/> code for none) as <paramref name="run"/>'s.</summary>
    public static async Task PlantWarningsAsync(ServiceTestHost service, RunRecord run, params (string Path, string Message, string? Code, string[] Args)[] warnings)
    {
        await using var db = StateDatabase.Open(service.DataDirectory);
        db.RunWarnings.AddRange(warnings.Select((w, i) => new RunWarningRecord
        {
            RunId = run.Id,
            Sequence = i,
            Path = w.Path.Length == 0 ? null : w.Path,
            Message = w.Message,
            Code = w.Code,
            Args = w.Code is null ? null : [.. w.Args],
        }));
        db.Runs.Attach(run);
        run.WarningCount = warnings.Length;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }
}
