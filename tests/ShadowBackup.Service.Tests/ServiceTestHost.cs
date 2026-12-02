using Grpc.Net.Client;

using Microsoft.AspNetCore.Builder;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// The real service, hosted in-process on a unique pipe name with its data folder in a temp directory. Tests talk to
/// it through the real generated client over the real named pipe (<see cref="ServiceChannel"/>).
/// </summary>
internal sealed class ServiceTestHost : IAsyncDisposable
{
    private readonly TempDirectory _dataDirectory = new();
    private readonly List<GrpcChannel> _channels = [];
    private WebApplication? _app;

    private ServiceTestHost()
    {
    }

    /// <summary>The pipe this instance listens on: unique per host, so tests run in parallel.</summary>
    public string PipeName { get; } = $"ShadowBackup.Tests.{Guid.NewGuid():N}";

    /// <summary>The service's data folder (<c>%ProgramData%\ShadowBackup</c> in production).</summary>
    public string DataDirectory => _dataDirectory.Path;

    /// <summary>The running service's container.</summary>
    public IServiceProvider Services => _app?.Services ?? throw new InvalidOperationException("The service is not running.");

    /// <summary>Builds and starts the service. <paramref name="settings"/> override configuration keys, for example <c>ShadowBackup:PipeName</c>.</summary>
    public static async Task<ServiceTestHost> StartAsync(params string[] settings)
    {
        var host = new ServiceTestHost();
        try
        {
            string[] args =
            [
                $"--{ServiceSettings.SectionName}:{nameof(ServiceSettings.PipeName)}={host.PipeName}",
                $"--{ServiceSettings.SectionName}:{nameof(ServiceSettings.DataDirectory)}={host.DataDirectory}",
                .. settings.Select(setting => $"--{setting}"),
            ];
            host._app = ServiceApplication.Create(args);
            await host._app.StartAsync(TestContext.Current.CancellationToken);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>A channel to this instance through the real client connection code.</summary>
    public GrpcChannel CreateChannel()
    {
        var channel = ServiceChannel.Create(PipeName);
        _channels.Add(channel);
        return channel;
    }

    public ServiceInfo.ServiceInfoClient ServiceInfoClient() => new(CreateChannel());

    /// <summary>The CLI, pointed at this instance.</summary>
    public CliRunner Cli() => new CliRunner().WithEnvironment(CliEnvironment.PipeVariable, PipeName);

    public async ValueTask DisposeAsync()
    {
        foreach (var channel in _channels)
        {
            channel.Dispose();
        }

        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }

        _dataDirectory.Dispose();
    }
}
