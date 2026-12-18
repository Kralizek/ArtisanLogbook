using ArtisanLogbook.Runtime;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ArtisanLogbook.Desktop;

internal sealed class DesktopSession : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<Controls> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DesktopSession(ApplicationPaths paths, DesktopLog log, bool verbose)
    {
        Completion = Task.Run(async () =>
        {
            try
            {
                if (_stop.IsCancellationRequested) return;
                CancellationTokenRegistration stop = default;
                // Before startup is complete the UI may request exit, but C10 still owns startup and cleanup ordering.
                try
                {
                    await CompanionHost.RunOwnedAsync(paths, () =>
                    {
                        var settings = CompanionRuntimeConfiguration.Resolve(paths, new CompanionSettingsStore(paths));
                        WebApplicationBuilder builder = CompanionHost.CreateBuilder(paths, settings,
                            typeof(DesktopSession).Assembly.GetName().Name!);
                        if (verbose) builder.Logging.SetMinimumLevel(LogLevel.Debug);
                        builder.Logging.AddProvider(log);
                        return builder.Build();
                    }, services =>
                    {
                        var lifetime = services.GetRequiredService<IHostApplicationLifetime>();
                        stop = _stop.Token.Register(lifetime.StopApplication);
                        _ready.TrySetResult(new(services));
                    });
                }
                finally
                {
                    stop.Dispose();
                }
            }
            catch (CompanionHostInUseException) { throw; }
            catch (Exception exception)
            {
                log.Record(LogLevel.Error, nameof(DesktopSession), default, exception);
                throw;
            }
        });
    }

    public Task Completion { get; }
    public Controls? Current => !Completion.IsCompleted && _ready.Task.IsCompletedSuccessfully ? _ready.Task.Result : null;

    public async Task<Controls> WaitUntilReadyAsync()
    {
        if (await Task.WhenAny(_ready.Task, Completion) == Completion)
        {
            await Completion;
            throw new InvalidOperationException("The Companion stopped before it became ready.");
        }
        return await _ready.Task;
    }

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        await Completion;
    }

    public void Dispose() => _stop.Dispose();

    internal sealed class Controls(IServiceProvider services)
    {
        private readonly CompanionHttpEndpoint _endpoint = services.GetRequiredService<CompanionHttpEndpoint>();
        private readonly IHostApplicationLifetime _lifetime = services.GetRequiredService<IHostApplicationLifetime>();
        private readonly CompanionApplicationStatus _application = services.GetRequiredService<CompanionApplicationStatus>();
        private readonly SourceMonitor _monitor = services.GetRequiredService<SourceMonitor>();
        private readonly SynchronizationRuntimeStatus _sync = services.GetRequiredService<SynchronizationRuntimeStatus>();
        private readonly SynchronizationManagement _management = services.GetRequiredService<SynchronizationManagement>();

        public Uri BrowserTarget(bool settings)
        {
            if (_lifetime.ApplicationStopping.IsCancellationRequested ||
                !Uri.TryCreate(_endpoint.ListeningUrl, UriKind.Absolute, out Uri? address) ||
                address.Scheme != Uri.UriSchemeHttp || address.Host != "127.0.0.1" || address.Port == 0)
                throw new InvalidOperationException("The Companion has no confirmed local dashboard address.");
            return new Uri(address, settings ? "/companion" : "/");
        }

        public void Synchronize() => _management.SubmitRun();

        public bool RequiresSharedDirectoryReplacementConfirmation(string directory) =>
            _management.RequiresSharedDirectoryReplacementConfirmation(directory);

        public bool ConfigureSharedDirectory(string directory, bool confirmedActiveReplacement) =>
            _management.ConfigureSharedDirectory(directory, confirmedActiveReplacement, _lifetime.ApplicationStopping);

        public TrayStatus Read()
        {
            var (state, degraded) = _application.ReadLifecycle();
            MonitoringStatus monitoring = _monitor.Read();
            return TrayStatus.From(state, degraded, monitoring.Phase, monitoring.Configuration.EffectiveSettings.InstallationRoots.Count != 0,
                _sync.Current);
        }
    }
}
