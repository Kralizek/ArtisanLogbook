using System.Reactive.Concurrency;

using ArtisanLogbook.ImportService;
using ArtisanLogbook.RemoteStorage;
using ArtisanLogbook.Runtime.History;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace ArtisanLogbook.Runtime;

public static class CompanionHostingExtensions
{
    /// <summary>Configure the embedded loopback host: the preferred port, or an OS-assigned loopback port when it is owned elsewhere.</summary>
    public static WebApplicationBuilder ConfigureCompanionHost(
        this WebApplicationBuilder builder, CompanionRuntimeConfiguration configuration, bool requirePreferredPort = false)
    {
        CompanionHttpEndpoint endpoint = CompanionHttpEndpoint.Select(configuration.EffectiveSettings.Http.PreferredPort);
        if (requirePreferredPort && endpoint.FallbackUsed)
            throw new IOException($"The required loopback port {endpoint.PreferredPort} is already in use.");
        builder.Services.AddSingleton(endpoint);
        builder.WebHost.UseKestrel(options => options.Limits.MaxRequestBodySize = LocalApiSecurityMiddleware.MaxKestrelBodyBytes)
            .UseUrls(endpoint.RequestedUrl);
        builder.Host.UseConsoleLifetime();
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
        return builder;
    }

    public static Task RunCompanionAsync(this WebApplication app, CancellationToken cancellationToken = default) =>
        app.RunCompanionAsync(onStarted: null, cancellationToken);

    internal static async Task RunCompanionAsync(this WebApplication app, Action? onStarted,
        CancellationToken cancellationToken = default)
    {
        Exception? runFailure = null;
        try
        {
            await app.StartAsync(cancellationToken);
            onStarted?.Invoke();
            await app.WaitForShutdownAsync(cancellationToken);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            runFailure = exception;
            throw;
        }
        catch (Exception exception)
        {
            runFailure = exception;
            app.Services.GetRequiredService<CompanionApplicationStatus>()
                .Fail("host-failed", "The Companion host could not start or continue running.", exception);
            throw;
        }
        finally
        {
            CompanionWorkAdmission admission = app.Services.GetRequiredService<CompanionWorkAdmission>();
            admission.StopAccepting();
            using CancellationTokenSource deadline = new(app.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
            try
            {
                await admission.DrainAsync(deadline.Token);
            }
            catch (Exception cleanupFailure)
            {
                app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(CompanionHostingExtensions))
                    .LogError(cleanupFailure, "Companion final work drain failed.");
                if (runFailure is not null)
                    throw new AggregateException("Companion execution and final work drain both failed.", runFailure, cleanupFailure);
                throw;
            }
        }
    }

    public static IServiceCollection AddArtisanLogbookCompanion(
        this IServiceCollection services, ApplicationPaths paths, CompanionRuntimeConfiguration configuration)
    {
        CompanionSettingsStore.Validate(configuration.EffectiveSettings);
        if (services.Any(service => service.ServiceType == typeof(Store)))
            throw new InvalidOperationException("Companion history ownership has already been registered for this host.");
        if (!Path.IsPathFullyQualified(configuration.DatabasePath))
            throw new ArgumentException("The runtime database path must be absolute.", nameof(configuration));
        services.TryAddSingleton(new CompanionHttpEndpoint(configuration.EffectiveSettings.Http.PreferredPort, false));
        services.AddSingleton(paths);
        services.AddSingleton(configuration);
        services.AddSingleton<CompanionSettingsStore>();
        services.AddSingleton<CompanionSettingsMutationGate>();
        services.AddSingleton(new InstallationCandidateHints(InstallationDiscovery.CurrentHints));
        services.AddSingleton<InstallationOptions>();
        services.AddSingleton(_ => new ApplicationStateStore(paths.ApplicationStateDatabase));
        services.AddSingleton<InstallationDiscovery>();
        services.TryAddSingleton<IScheduler>(TaskPoolScheduler.Default);
        services.AddSingleton<SavedVariablesSnapshotReader>();
        services.AddSingleton(_ => new MonitoringCheckpointStore(ApplicationPaths.MonitoringCheckpointFile(configuration.DatabasePath)));
        services.AddSingleton<MonitoringCheckpoints>();
        services.AddSingleton<Store>(_ => new Store(configuration.DatabasePath));
        services.AddSingleton<ICraftHistoryRepository, CraftHistoryRepository>();
        services.AddSingleton<ICraftConfigurationRepository, CraftConfigurationRepository>();
        services.AddSingleton<IHistoryAnalysisRepository, HistoryAnalysisRepository>();
        services.AddSingleton<IHistoryDimensionRepository, HistoryDimensionRepository>();
        services.AddSingleton<CompanionImportService>();
        services.AddSingleton<CompanionApplicationStatus>();
        services.AddSingleton<CompanionWorkAdmission>();
        services.AddSingleton<HistoryChangeSignal>();
        services.AddSingleton<CompanionRuntimeImports>();
        services.AddHostedService<CompanionRuntimeLifecycle>();
        services.AddSingleton<SourceChangeFeed>();
        services.AddSingleton<SourceReconciler>();
        services.AddSingleton<SourceMonitor>();
        services.AddHostedService(provider => provider.GetRequiredService<SourceMonitor>());
        services.AddCompanionApi();
        // Registered after every other hosted service, so it stops first and before the lifecycle releases the store.
        services.TryAddSingleton<OneDriveEnvironment>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SynchronizationClock>(provider => new SystemSynchronizationClock(provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(new SynchronizationSchedulePolicy());
        services.TryAddSingleton<DirectoryStorageFactory>(_ => directory => new LocalDirectoryStorage(directory));
        services.AddSingleton<SynchronizationDestinations>();
        services.AddSingleton<SynchronizationRuntimeStatus>();
        services.AddSingleton<SynchronizationWorker>();
        services.AddHostedService(provider => provider.GetRequiredService<SynchronizationWorker>());
        // After the worker, so an interactive sign-in is cancelled and awaited before the worker stops.
        services.TryAddSingleton(new OneDriveSignInOptions());
        services.AddSingleton<OneDriveSignInTracker>();
        services.AddHostedService(provider => provider.GetRequiredService<OneDriveSignInTracker>());
        services.AddSingleton<SynchronizationManagement>();
        return services;
    }
}
