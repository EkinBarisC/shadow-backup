using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Service.Usage;

namespace ShadowBackup.Service.Tests;

/// <summary>A destination whose free and total space the test sets, to fake a nearly full disk.</summary>
internal sealed class FixedDestinationSpace(long free, long total) : IDestinationSpace
{
    private long _free = free;

    /// <summary>The free space reported from the next measurement on.</summary>
    public long Free
    {
        get => Interlocked.Read(ref _free);
        set => Interlocked.Exchange(ref _free, value);
    }

    public long Total { get; } = total;

    /// <summary>The path last measured.</summary>
    public string? LastPath { get; private set; }

    public DestinationSpace? Measure(string path)
    {
        LastPath = path;
        return new DestinationSpace(Free, Total);
    }

    /// <summary>A <c>configureServices</c> hook that makes the service measure through this.</summary>
    public void Replace(IServiceCollection services)
    {
        services.RemoveAll<IDestinationSpace>();
        services.AddSingleton<IDestinationSpace>(this);
    }
}
