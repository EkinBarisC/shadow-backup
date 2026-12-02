using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.EventLog;

using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Authorization;
using ShadowBackup.Service.Rpc;
using ShadowBackup.Service.State;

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
        StateFolder.Secure(settings.DataDirectory);
        StateFolder.Secure(settings.VssStateDirectory);
        ConfigureLogging(builder.Logging, settings);

        builder.WebHost.UseNamedPipes(options =>
        {
            // CurrentUserOnly would restrict the pipe to the service account; the explicit ACL decides instead.
            options.CurrentUserOnly = false;
            options.PipeSecurity = ServicePipeSecurity.Create();
        });
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ListenNamedPipe(settings.PipeName, listen => listen.Protocols = HttpProtocols.Http2));

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddDbContext<StateDbContext>(options => options.UseSqlite($"Data Source={settings.DatabasePath};Pooling=False"));
        builder.Services.AddSingleton<KeyProtector>();
        builder.Services.AddScoped<RegisteredRepositories>();

        // Every call goes through the authorization layer; each handler declares what its caller must be (ADR 0008).
        builder.Services.AddGrpc(options => options.Interceptors.Add<AuthorizationInterceptor>());
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        MigrateState(app.Services);
        app.MapGrpcService<ServiceInfoRpc>();
        app.MapGrpcService<RepositoriesRpc>();

        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ShadowBackup.Service");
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

        logging.AddEventLog(eventLog => eventLog.SourceName = EventLogSource);
        logging.AddFilter<EventLogLoggerProvider>(level => level >= LogLevel.Error);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Shadow Backup service {Version} listening on pipe {PipeName}, data in {DataDirectory}")]
    private static partial void LogStarted(ILogger logger, string version, string pipeName, string dataDirectory);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shadow Backup service stopping")]
    private static partial void LogStopping(ILogger logger);
}
