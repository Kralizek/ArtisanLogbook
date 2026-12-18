using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ArtisanLogbook.Runtime;

public static class CompanionHost
{
    private static readonly ConcurrentDictionary<FileStream, WebApplication> RetainedHosts = new();

    public static WebApplicationBuilder CreateBuilder(ApplicationPaths paths, CompanionRuntimeConfiguration configuration,
        string applicationName, bool requirePreferredPort = false, OneDriveEnvironment? oneDrive = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = applicationName
        });
        builder.ConfigureCompanionHost(configuration, requirePreferredPort);
        builder.Configuration.AddEnvironmentVariables();
        builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
        if (oneDrive is not null) builder.Services.AddSingleton(oneDrive);
        builder.Services.AddArtisanLogbookCompanion(paths, configuration);
        return builder;
    }

    // Hold through host disposal. The file stays in place so competing processes always lock the same file.
    // DuckDB still independently protects the database from standalone commands and other data directories.
    public static FileStream AcquireOwnership(ApplicationPaths paths)
    {
        Directory.CreateDirectory(paths.DataDirectory);
        try
        {
            return new FileStream(Path.Combine(paths.DataDirectory, "companion-host.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
        {
            throw new CompanionHostInUseException(exception);
        }
    }

    /// <summary>Runs a host while retaining its lease and services until all admitted synchronization work exits.</summary>
    public static async Task RunOwnedAsync(ApplicationPaths paths, Func<WebApplication> build,
        Action<IServiceProvider>? onStarted = null)
    {
        FileStream ownership = AcquireOwnership(paths);
        WebApplication app;
        try
        {
            app = build();
        }
        catch
        {
            ownership.Dispose();
            throw;
        }

        ILogger logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(CompanionHost));
        Exception? failure = null;
        try
        {
            await app.RunCompanionAsync(onStarted is null ? null : () => onStarted(app.Services)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
            try
            {
                app.Lifetime.StopApplication();
            }
            catch (Exception stoppingFailure)
            {
                failure = new AggregateException(exception, stoppingFailure);
            }
        }

        Task quiescence = Task.WhenAll(
            app.Services.GetRequiredService<CompanionWorkAdmission>().DrainAsync(CancellationToken.None),
            app.Services.GetRequiredService<SynchronizationWorker>().Completion,
            app.Services.GetRequiredService<OneDriveSignInTracker>().Completion);
        if (failure is null && !quiescence.IsCompleted)
        {
            try
            {
                TimeSpan timeout = app.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
                await quiescence.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }

        if (!quiescence.IsCompletedSuccessfully)
        {
            RetainedHosts.TryAdd(ownership, app);
            logger.LogError("Companion shutdown is incomplete; host services and data-directory ownership remain held until work exits.");
            _ = DisposeRetainedAsync(app, ownership, quiescence, logger);
            failure ??= new InvalidOperationException("Companion shutdown did not complete; host ownership remains held.");
        }
        else
        {
            try
            {
                await DisposeOwnedAsync(app, ownership).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                RetainedHosts.TryAdd(ownership, app);
                logger.LogError(exception, "Companion host disposal failed; data-directory ownership remains held.");
                failure = failure is null ? exception : new AggregateException(failure, exception);
            }
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static async Task DisposeRetainedAsync(WebApplication app, FileStream ownership, Task quiescence, ILogger logger)
    {
        try
        {
            await quiescence.ConfigureAwait(false);
            await DisposeOwnedAsync(app, ownership).ConfigureAwait(false);
            RetainedHosts.TryRemove(ownership, out _);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Deferred Companion host cleanup failed; data-directory ownership remains held.");
        }
    }

    private static async Task DisposeOwnedAsync(WebApplication app, FileStream ownership)
    {
        await app.DisposeAsync().ConfigureAwait(false);
        ownership.Dispose();
    }
}

public sealed class CompanionHostInUseException(IOException innerException)
    : IOException("The Companion is already running for this data directory, which is locked. Use the existing tray icon, " +
        "or exit the tray application or stop the running serve command and retry. Do not delete the lock file.", innerException);
