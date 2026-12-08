using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.EventLog;

using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

using ShadowBackup.Contracts;
using ShadowBackup.FileSystem;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Feed;
using ShadowBackup.Service.Index;
using ShadowBackup.Service.Plans;
using ShadowBackup.Service.Rpc;
using ShadowBackup.Service.Runs;
using ShadowBackup.Service.Scheduling;
using ShadowBackup.Service.State;
using ShadowBackup.Service.Updates;
using ShadowBackup.Service.Usage;
using ShadowBackup.Windows;

using Vss.Net;

using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace ShadowBackup.Service;

/// <summary>
/// Builds the service: a Generic Host that runs as a Windows service under the service control manager (and as a
/// console app otherwise), serving gRPC on a named pipe only.
/// </summary>
internal static partial class ServiceApplication
{
    /// <summary>The Windows Event Log source critical events are written under (registered by the setup script).</summary>
    public const string EventLogSource = "Shadow Backup";

    /// <summary>The service, configured from appsettings.json, the environment and <paramref name="args"/>.</summary>
    /// <param name="args">The command line; <c>--ShadowBackup:Key=value</c> overrides a setting.</param>
    /// <param name="configureServices">
    /// Runs after the service's own registrations, so it can replace them (tests swap in a fake <see cref="TimeProvider"/>
    /// or system-event source).
    /// </param>
    public static WebApplication Create(string[] args, Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,

            // Under the SCM the working directory is System32; settings live next to the executable.
            ContentRootPath = AppContext.BaseDirectory,
        });

        var settings = builder.Configuration.GetSection(ServiceSettings.SectionName).Get<ServiceSettings>() ?? new ServiceSettings();
        builder.Services.AddSingleton(settings);
        builder.Services.AddWindowsService(options => options.ServiceName = ServiceEndpoint.ServiceName);

        // Nothing in these folders is trusted until only SYSTEM and Administrators can write there (ADR 0012).
        IReadOnlyList<string> untrusted = [.. StateFolder.Secure(settings.DataDirectory), .. StateFolder.Secure(settings.VssStateDirectory)];
        StateFolder.SecureUpdates(settings.UpdatesDirectory);
        ConfigureLogging(builder.Logging, settings);

        builder.WebHost.UseNamedPipes(options =>
        {
            // CurrentUserOnly would restrict the pipe to the service account; the explicit ACL decides instead.
            options.CurrentUserOnly = false;
            options.PipeSecurity = ServicePipeSecurity.Create();
        });
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ListenNamedPipe(settings.PipeName, listen => listen.Protocols = HttpProtocols.Http2));

        // A connection that never closes must not use up the shutdown timeout the hosted services below need to stop.
        DrainLimitedServer.Decorate(builder.Services, DrainLimitedServer.DefaultDrainLimit);

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddDbContext<StateDbContext>(options => options.UseSqlite($"Data Source={settings.DatabasePath};Pooling=False"));
        builder.Services.AddSingleton<KeyProtector>();
        builder.Services.AddScoped<RegisteredRepositories>();
        builder.Services.AddScoped<SavedPlans>();
        builder.Services.AddScoped<PlanInfos>();
        builder.Services.AddSingleton<PlanWaitingReasons>();

        // Every change to runs, plans and repositories, for the clients watching (Events.Watch).
        builder.Services.AddSingleton<ServiceEvents>();

        // Runs read sources with backup semantics, through one shadow copy set per run (ADR 0010, ADR 0014). One
        // requester per process: a second one under the same name would take this one's live sets for orphans.
        builder.Services.AddSingleton<IFileSystemMetadata>(WindowsFileSystemMetadata.Instance);
        builder.Services.AddSingleton(new VssRequester(new VssRequesterOptions { Name = ServiceEndpoint.ServiceName, StateDirectory = settings.VssStateDirectory }));
        builder.Services.AddSingleton<RunMetrics>();
        builder.Services.AddSingleton<RunCoordinator>();
        builder.Services.AddHostedService(services => services.GetRequiredService<RunCoordinator>());

        // Plans run on their triggers (ADR 0015). Registered after the coordinator, so it stops first on shutdown.
        builder.Services.AddSingleton<ISystemEvents>(_ => new WindowsSystemEvents());
        builder.Services.AddSingleton<PlanRunner>();

        // The tray apps' idle reports, for the wait-for-idle condition (ADR 0020).
        builder.Services.AddSingleton<IdleReports>();
        builder.Services.AddSingleton<IIdleSource>(services => services.GetRequiredService<IdleReports>());
        builder.Services.AddSingleton<MaintenanceScheduler>();
        // The daily Update check against GitHub Releases (ADR 0017), started by the scheduler's passes.
        builder.Services.AddSingleton(RunningRelease.Current);
        builder.Services.AddSingleton<IReleaseFeed, GitHubReleaseFeed>();
        builder.Services.AddSingleton<UpdateChecker>();
        builder.Services.AddSingleton<UpdateDownloader>();
        builder.Services.AddSingleton<PlanScheduler>();
        builder.Services.AddHostedService(services => services.GetRequiredService<PlanScheduler>());

        // The index cache behind Browse (ADR 0012), kept up to date in the background.
        builder.Services.AddSingleton(services => IndexStore.Open(settings.IndexPath, services.GetRequiredService<ILoggerFactory>().CreateLogger<IndexStore>()));
        builder.Services.AddSingleton<IndexingGate>();
        builder.Services.AddSingleton<SnapshotIndexer>();

        // Repository usage (Repositories.GetUsage), measured after each reconcile of the index cache.
        builder.Services.AddSingleton<IDestinationSpace, WindowsDestinationSpace>();
        builder.Services.AddSingleton<RepositoryUsageMonitor>();
        builder.Services.AddHostedService(services => services.GetRequiredService<SnapshotIndexer>());

        // Every call goes through the authorization layer; each handler declares what its caller must be (ADR 0008).
        builder.Services.AddGrpc(options => options.Interceptors.Add<AuthorizationInterceptor>());
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        MigrateState(app.Services);

        // What the MSI was told at install time (UPDATECHECK=0), before the update check can first run.
        InstallerOptions.Apply(app.Services);

        // Checked (and rebuilt if damaged) before any call can read it.
        app.Services.GetRequiredService<IndexStore>();

        // Before any client can start a run: runs still "running" were cut off by a crash.
        app.Services.GetRequiredService<RunCoordinator>().RecoverInterruptedRuns();
        app.MapGrpcService<ServiceInfoRpc>();
        app.MapGrpcService<RepositoriesRpc>();
        app.MapGrpcService<RunsRpc>();
        app.MapGrpcService<SnapshotsRpc>();
        app.MapGrpcService<PlansRpc>();
        app.MapGrpcService<EventsRpc>();
        app.MapGrpcService<DiagnosticsRpc>();
        app.MapGrpcService<PresenceRpc>();
        app.MapGrpcService<UpdatesRpc>();

        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ShadowBackup.Service");
        foreach (var path in untrusted)
        {
            LogUntrustedStateDeleted(logger, path);
        }

        if (!ProcessPrivileges.TryEnableBackupPrivilege())
        {
            LogNoBackupPrivilege(logger);
        }

        app.Lifetime.ApplicationStarted.Register(() => LogStarted(logger, ServiceInfoRpc.ProductVersion, settings.PipeName, settings.DataDirectory));
        app.Lifetime.ApplicationStopping.Register(() => LogStopping(logger));
        return app;
    }

    /// <summary>Brings the state database up to the latest migration, creating it on first start.</summary>
    private static void MigrateState(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<StateDbContext>().Database.Migrate();
    }

    /// <summary>
    /// Structured JSON lines in daily rolling files under <see cref="ServiceSettings.LogDirectory"/>; errors and critical
    /// events also in the Windows Event Log; the console only when running as a console app.
    /// </summary>
    private static void ConfigureLogging(ILoggingBuilder logging, ServiceSettings settings)
    {
        logging.ClearProviders();
        logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
        if (!WindowsServiceHelpers.IsWindowsService())
        {
            logging.AddSimpleConsole();
        }

        var fileLogger = new LoggerConfiguration()
            // AddSerilog exempts this provider from the Logging section's filters, so the levels are set here.
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Grpc", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
            .WriteTo.File(
                new CompactJsonFormatter(),
                Path.Combine(settings.LogDirectory, "service-.log"),
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 16 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 31)
            .CreateLogger();
        logging.AddSerilog(fileLogger, dispose: true);

        // Best effort: an Event Log that refuses the write must not fail the run or request that logged.
        logging.Services.AddSingleton<ILoggerProvider>(
            new BestEffortLoggerProvider(new EventLogLoggerProvider(new EventLogSettings { SourceName = EventLogSource })));
        logging.AddFilter<BestEffortLoggerProvider>(level => level >= LogLevel.Error);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Shadow Backup service {Version} listening on pipe {PipeName}, data in {DataDirectory}")]
    private static partial void LogStarted(ILogger logger, string version, string pipeName, string dataDirectory);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The service account does not hold the backup privilege, so backups read only the files it may open")]
    private static partial void LogNoBackupPrivilege(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Deleted {Path} from the service's state: an account other than the service account, SYSTEM or Administrators owned it or had access to it")]
    private static partial void LogUntrustedStateDeleted(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shadow Backup service stopping")]
    private static partial void LogStopping(ILogger logger);
}
