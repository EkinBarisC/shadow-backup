using System.Globalization;
using System.Reflection;

using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;

namespace ShadowBackup.Benchmarks;

/// <summary>Bytes one benchmark invocation processes; the <see cref="ThroughputColumn"/> divides it by the mean time.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ProcessedBytesAttribute(long bytes) : Attribute
{
    public long Bytes { get; } = bytes;
}

/// <summary>Shows MiB/s for benchmark classes marked with <see cref="ProcessedBytesAttribute"/>.</summary>
public sealed class ThroughputColumn : IColumn
{
    public string Id => nameof(ThroughputColumn);

    public string ColumnName => "Throughput";

    public bool AlwaysShow => true;

    public ColumnCategory Category => ColumnCategory.Custom;

    public int PriorityInCategory => 0;

    public bool IsNumeric => true;

    public UnitType UnitType => UnitType.Dimensionless;

    public string Legend => "Processed data per second (MiB/s)";

    public string GetValue(Summary summary, BenchmarkCase benchmarkCase) => GetValue(summary, benchmarkCase, SummaryStyle.Default);

    public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(benchmarkCase);
        var bytes = benchmarkCase.Descriptor.Type.GetCustomAttribute<ProcessedBytesAttribute>()?.Bytes;
        var meanNs = summary[benchmarkCase]?.ResultStatistics?.Mean;
        if (bytes is null || meanNs is not > 0)
        {
            return "-";
        }

        var mibPerSecond = bytes.Value / (1024.0 * 1024.0) / (meanNs.Value / 1e9);
        return mibPerSecond.ToString("N0", CultureInfo.InvariantCulture) + " MiB/s";
    }

    public bool IsAvailable(Summary summary) => true;

    public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;
}
