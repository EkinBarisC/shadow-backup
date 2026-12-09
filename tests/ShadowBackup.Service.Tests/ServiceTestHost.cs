using Grpc.Net.Client;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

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
    private string[] _args = [];
    private Action<IServiceCollection>? _configureServices;
    private WebApplication? _app;

    private ServiceTestHost()
    {
    }

    /// <summary>The pipe this instance listens on: unique per host, so tests run in parallel.</summary>
    public string PipeName { get; } = $"ShadowBackup.Tests.{Guid.NewGuid():N}";

    /// <summary>The account this in-process service runs as (the test's own; LocalSystem when installed), which clients verify.</summary>
    public static System.Security.Principal.SecurityIdentifier ServiceAccount { get; } = CurrentUser();

    private static System.Security.Principal.SecurityIdentifier CurrentUser()
    {
        using var current = System.Security.Principal.WindowsIdentity.GetCurrent();
        return current.User!;
    }

    /// <summary>The service's data folder (<c>%ProgramData%\ShadowBackup</c> in production).</summary>
    public string DataDirectory => _dataDirectory.Path;

    /// <summary>Where this instance's Vss.Net records its sets (<c>%ProgramData%\Vss.Net</c> in production).</summary>
    public string VssStateDirectory => Path.Combine(_dataDirectory.Path, "Vss.Net");

    /// <summary>
    /// The environment variable naming a folder where every test host keeps a copy of its service logs when it stops,
    /// so CI can upload them after a failure (the data folder itself is deleted).
    /// </summary>
    public const string LogArchiveVariable = "SHADOWBACKUP_TEST_SERVICE_LOGS";

    /// <summary>
    /// Where this host copies its service logs (into a folder named after <see cref="PipeName"/>) when it is disposed;
    /// <see langword="null"/> keeps none. Defaults to <see cref="LogArchiveVariable"/>.
    /// </summary>
    public string? LogArchiveDirectory { get; set; } = Environment.GetEnvironmentVariable(LogArchiveVariable) is { Length: > 0 } archive ? archive : null;

    /// <summary>The running service's container.</summary>
    public IServiceProvider Services => _app?.Services ?? throw new InvalidOperationException("The service is not running.");

    /// <summary>Builds and starts the service. <paramref name="settings"/> override configuration keys, for example <c>ShadowBackup:PipeName</c>.</summary>
    public static Task<ServiceTestHost> StartAsync(params string[] settings) => StartAsync(configureServices: null, settings);

    /// <summary>
    /// Builds and starts the service with <paramref name="configureServices"/> applied after its own registrations, so
    /// a test can replace them (a fake <see cref="TimeProvider"/>, a fake system-event source).
    /// </summary>
    public static async Task<ServiceTestHost> StartAsync(Action<IServiceCollection>? configureServices, params string[] settings)
    {
        var host = new ServiceTestHost { _configureServices = configureServices };
        try
        {
            host._args =
            [
                $"--{ServiceSettings.SectionName}:{nameof(ServiceSettings.PipeName)}={host.PipeName}",
                $"--{ServiceSettings.SectionName}:{nameof(ServiceSettings.DataDirectory)}={host.DataDirectory}",
                $"--{ServiceSettings.SectionName}:{nameof(ServiceSettings.VssStateDirectory)}={host.VssStateDirectory}",

                // Never GitHub: a test that wants a release feed serves one (FakeGitHubReleases) and overrides this.
                $"--{FakeGitHubReleases.UnreachableSetting()}",
                .. settings.Select(setting => $"--{setting}"),
            ];
            await host.StartAppAsync();
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>Stops the service and starts a new instance on the same pipe and data folder, as after a reboot.</summary>
    public async Task RestartAsync()
    {
        await StopAppAsync();
        await StartAppAsync();
    }

    /// <summary>Stops the service but keeps its data folder, so a test can inspect what it left behind.</summary>
    public Task StopAsync() => StopAppAsync();

    /// <summary>Starts a new instance on the same pipe and data folder after <see cref="StopAsync"/>, as when the service is started again.</summary>
    public Task StartAgainAsync() => _app is null ? StartAppAsync() : throw new InvalidOperationException("The service is already running.");

    /// <summary>A channel to this instance through the real client connection code.</summary>
    public GrpcChannel CreateChannel()
    {
        var channel = ServiceChannel.Create(PipeName, serviceAccount: ServiceAccount);
        _channels.Add(channel);
        return channel;
    }

    public ServiceInfo.ServiceInfoClient ServiceInfoClient() => new(CreateChannel());

    public Repositories.RepositoriesClient RepositoriesClient() => new(CreateChannel());

    public Contracts.Runs.RunsClient RunsClient() => new(CreateChannel());

    public Contracts.Snapshots.SnapshotsClient SnapshotsClient() => new(CreateChannel());
    public Contracts.Plans.PlansClient PlansClient() => new(CreateChannel());

    /// <summary>
    /// A <c>configureServices</c> hook: backups read their sources live, without trying VSS and without the fallback
    /// warning (as the CLI runner does by default), so outcomes are the same elevated or not.
    /// </summary>
    public static void ReadLive(IServiceCollection services) => services.RemoveAll<Vss.Net.VssRequester>();

    /// <summary>A <c>configureServices</c> hook: <see cref="ReadLive"/>, reading through <paramref name="fileSystem"/>.</summary>
    public static Action<IServiceCollection> ReadLiveThrough(FileSystem.IFileSystemMetadata fileSystem) => services =>
    {
        ReadLive(services);
        services.RemoveAll<FileSystem.IFileSystemMetadata>();
        services.AddSingleton(fileSystem);
    };

    /// <summary>
    /// Registers a new repository at <paramref name="path"/> under <paramref name="name"/>, created with test parameters
    /// (fast key derivation; with <paramref name="smallPacks"/>, 16 KiB packs so small files span many).
    /// </summary>
    public async Task RegisterRepositoryAsync(string path, string name, string password, bool smallPacks = false)
    {
        var backend = new Storage.LocalFileSystemBackend(path);
        var ct = TestContext.Current.CancellationToken;
        using (smallPacks ? await TestRepository.InitSmallAsync(backend, password, ct) : await TestRepository.InitAsync(backend, password, ct))
        {
        }

        await RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = path, Name = name, Password = password }, cancellationToken: ct);
    }

    /// <summary>The CLI, pointed at this instance.</summary>
    public CliRunner Cli() => new CliRunner().Online().WithEnvironment(CliEnvironment.PipeVariable, PipeName);

    public async ValueTask DisposeAsync()
    {
        await StopAppAsync();
        ArchiveLogs();
        _dataDirectory.Dispose();
    }

    private void ArchiveLogs()
    {
        var logs = Path.Combine(DataDirectory, "logs");
        if (LogArchiveDirectory is null || !Directory.Exists(logs))
        {
            return;
        }

        var target = Directory.CreateDirectory(Path.Combine(LogArchiveDirectory, PipeName));
        foreach (var file in Directory.EnumerateFiles(logs))
        {
            File.Copy(file, Path.Combine(target.FullName, Path.GetFileName(file)), overwrite: true);
        }
    }

    private async Task StartAppAsync()
    {
        _app = ServiceApplication.Create(_args, services =>
        {
            // The host's default 30 s to stop every service is too little on a CI runner's slow disk.
            services.Configure<HostOptions>(options => options.ShutdownTimeout = TestPatience.ServiceShutdown);
            _configureServices?.Invoke(services);
        });
        await _app.StartAsync(TestContext.Current.CancellationToken);
    }

    private async Task StopAppAsync()
    {
        foreach (var channel in _channels)
        {
            channel.Dispose();
        }

        _channels.Clear();
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
            _app = null;
        }
    }
}
