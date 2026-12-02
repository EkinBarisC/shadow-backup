using System.Diagnostics.Metrics;

using ShadowBackup.Service.State;

namespace ShadowBackup.Service.Runs;

/// <summary>
/// The service's <see cref="System.Diagnostics.Metrics"/> instruments for runs, throughput and queue state, for
/// <c>dotnet-counters monitor -n ShadowBackup.Service --counters ShadowBackup.Service</c>.
/// </summary>
internal sealed class RunMetrics
{
    public const string MeterName = "ShadowBackup.Service";

    private readonly Counter<long> _started;
    private readonly Counter<long> _ended;
    private readonly UpDownCounter<long> _queued;
    private readonly UpDownCounter<long> _active;
    private readonly Counter<long> _bytesRead;
    private readonly Counter<long> _bytesAdded;
    private readonly Counter<long> _files;

    public RunMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _started = meter.CreateCounter<long>("shadowbackup.runs.started", "{run}", "Runs started.");
        _ended = meter.CreateCounter<long>("shadowbackup.runs.ended", "{run}", "Runs ended, by status.");
        _queued = meter.CreateUpDownCounter<long>(
            "shadowbackup.runs.queued", "{run}", "Runs accepted and not yet reading: opening the repository, taking the shadow copy.");
        _active = meter.CreateUpDownCounter<long>("shadowbackup.runs.active", "{run}", "Runs in progress, queued or reading.");
        _bytesRead = meter.CreateCounter<long>("shadowbackup.backup.bytes_read", "By", "Bytes of file content read by backups.");
        _bytesAdded = meter.CreateCounter<long>("shadowbackup.backup.bytes_added", "By", "Bytes backups added to repositories.");
        _files = meter.CreateCounter<long>("shadowbackup.backup.files", "{file}", "Files stored by backups.");
    }

    /// <summary>A run was accepted: it is active and queued.</summary>
    public void Started(RunKindValue kind)
    {
        _started.Add(1, Tag(kind));
        _active.Add(1);
        _queued.Add(1);
    }

    /// <summary>A queued run began its work.</summary>
    public void Dequeued() => _queued.Add(-1);

    /// <summary>A run ended with <paramref name="status"/>; <paramref name="wasQueued"/> when it never left the queue.</summary>
    public void Ended(RunKindValue kind, RunStatusValue status, bool wasQueued)
    {
        if (wasQueued)
        {
            _queued.Add(-1);
        }

        _active.Add(-1);
        _ended.Add(1, Tag(kind), Tag(status));
    }

    /// <summary>A scheduled run was held back by a condition: it ended Skipped without starting.</summary>
    public void Skipped(RunKindValue kind) => _ended.Add(1, Tag(kind), Tag(RunStatusValue.Skipped));

    public void BytesRead(long bytes) => _bytesRead.Add(bytes);

    public void BackupStored(long files, long bytesAdded)
    {
        _files.Add(files);
        _bytesAdded.Add(bytesAdded);
    }

    /// <summary>The run kind's name in metrics and logs.</summary>
    public static string NameOf(RunKindValue kind) => kind switch
    {
        RunKindValue.Backup => "backup",
        RunKindValue.Restore => "restore",
        RunKindValue.Verify => "verify",
        RunKindValue.Forget => "forget",
        RunKindValue.Prune => "prune",
        RunKindValue.ChangePassword => "change-password",
        RunKindValue.NewRecoveryKey => "new-recovery-key",
        _ => "unknown",
    };

    private static KeyValuePair<string, object?> Tag(RunKindValue kind) => new("kind", NameOf(kind));

    private static KeyValuePair<string, object?> Tag(RunStatusValue status) => new("status", status.ToString());
}
