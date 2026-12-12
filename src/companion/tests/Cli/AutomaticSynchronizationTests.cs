using System.Net;

using ArtisanLogbook.Cli;
using ArtisanLogbook.History;
using ArtisanLogbook.ImportService;
using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Runtime;
using ArtisanLogbook.Synchronization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using NUnit.Framework;

using Spectre.Console.Testing;

using Tests.OneDrive;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace Tests.Cli;

[TestFixture]
public sealed class SynchronizationScheduleTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly SynchronizationSchedulePolicy Policy = new();
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    [Test]
    public void TheFirstCycleFollowsStartupAndRepeatedTriggersCoalesce()
    {
        SynchronizationSchedule schedule = new(Policy, Interval);
        schedule.Start(Start);
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + Policy.InitialDelay));
        schedule.Begin();
        schedule.Succeeded(Start);
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + Interval), "Periodic remote discovery without local changes.");

        schedule.Request(Start + TimeSpan.FromMinutes(1));
        schedule.Request(Start + TimeSpan.FromMinutes(2));
        schedule.Request(Start + TimeSpan.FromMinutes(3));
        Assert.That(schedule.Pending, Is.True);
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + TimeSpan.FromMinutes(1) + Policy.TriggerDelay),
            "Repeated triggers coalesce into one pending cycle at the earliest request.");
        schedule.Begin();
        Assert.That(schedule.Pending, Is.False, "One cycle serves every request made before it started.");
    }

    [Test]
    public void FrequentLocalImportsNeverPostponePeriodicSynchronization()
    {
        SynchronizationSchedule schedule = new(Policy, Interval);
        schedule.Start(Start);
        schedule.Begin();
        schedule.Succeeded(Start);
        DateTimeOffset periodic = schedule.NextAttempt;
        // A trigger after the periodic deadline minus the trigger delay must not move the periodic cycle later.
        schedule.Request(periodic - TimeSpan.FromSeconds(1));
        Assert.That(schedule.NextAttempt, Is.EqualTo(periodic));
        for (int second = 0; second < 600; second++)
            schedule.Request(Start + TimeSpan.FromSeconds(second));
        Assert.That(schedule.NextAttempt, Is.LessThanOrEqualTo(periodic));
    }

    [Test]
    public void BackoffRespectsRequiredDelaysCannotBeBypassedAndResetsAfterSuccess()
    {
        SynchronizationSchedule schedule = new(Policy, Interval);
        schedule.Start(Start);
        schedule.Begin();
        Assert.That(schedule.Retry(Start, null), Is.EqualTo(Policy.BackoffBase));
        schedule.Begin();
        Assert.That(schedule.Retry(Start, null), Is.EqualTo(Policy.BackoffBase * 2), "Exponential backoff.");
        schedule.Begin();
        Assert.That(schedule.Retry(Start, TimeSpan.FromMinutes(17)), Is.EqualTo(TimeSpan.FromMinutes(17)),
            "A provider-required delay is never shortened.");
        Assert.That(schedule.ConsecutiveFailures, Is.EqualTo(3));
        schedule.Request(Start);
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + TimeSpan.FromMinutes(17)), "Triggers cannot bypass backoff.");
        for (int failure = 0; failure < 30; failure++)
            schedule.Retry(Start, null);
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + Policy.BackoffCap), "Backoff is bounded.");

        schedule.Begin();
        schedule.Succeeded(Start);
        Assert.That(schedule.ConsecutiveFailures, Is.Zero);
        Assert.That(schedule.Retry(Start, null), Is.EqualTo(Policy.BackoffBase), "Success resets transient backoff.");
    }

    [Test]
    public void FailuresNeedingInterventionAreHeldUntilTheConfigurationChanges()
    {
        SynchronizationSchedule schedule = new(Policy, Interval);
        schedule.Start(Start);
        schedule.Begin();
        schedule.Hold(Start);
        Assert.That(schedule.Held, Is.True);
        schedule.Request(Start);
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + Policy.InterventionRetry), "No retry storm.");
        schedule.Release(Start + TimeSpan.FromMinutes(1));
        Assert.That(schedule.Held, Is.False);
        Assert.That(schedule.NextAttempt, Is.LessThanOrEqualTo(Start + TimeSpan.FromMinutes(1) + Policy.TriggerDelay));
    }
}

[TestFixture]
public sealed class AutomaticSynchronizationTests
{
    private static readonly GameContext Retail = new(GameProject.Retail);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(SynchronizationSettings.DefaultIntervalSeconds);
    private string _directory = null!;
    private string _shared = null!;
    private FakeGraph _graph = null!;
    private FakeIdentity _identity = null!;
    private ManualClock _clock = null!;
    private readonly Dictionary<string, MemoryTokenCache> _caches = [];
    private CancellationTokenSource _timeout = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ArtisanLogbook.AutoSync.Tests", Guid.NewGuid().ToString("N"));
        _shared = Path.Combine(_directory, "shared");
        Directory.CreateDirectory(_shared);
        _identity = new FakeIdentity();
        _graph = new FakeGraph();
        _graph.AcceptToken = _identity.IssuedTokens.Contains;
        _clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _caches.Clear();
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    }

    [TearDown]
    public void TearDown()
    {
        _timeout.Dispose();
        Assert.That(_graph.Violations, Is.Empty);
        _graph.Dispose();
        _identity.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public async Task SigningInAloneNeverStartsBackgroundSynchronization()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        int requests = _graph.Requests.Count;

        await using WebApplication app = Host(a);
        await app.StartAsync();
        SynchronizationRuntimeStatus status = app.Services.GetRequiredService<SynchronizationRuntimeStatus>();
        _clock.Advance(TimeSpan.FromDays(1));
        await app.StopAsync();
        Assert.That(status.Current.State, Is.EqualTo(SynchronizationState.Disabled));
        Assert.That(status.Current.Attempts, Is.Zero);
        Assert.That(_graph.Requests, Has.Count.EqualTo(requests), "Disabled synchronization makes no remote requests.");
    }

    [Test]
    public async Task TwoHostedInstallationsConvergeWhileImportingLocally()
    {
        ApplicationPaths a = Installation("a"), b = Installation("b");
        Seed(a, Craft("a-1"), Craft("a-2"));
        Seed(b, Craft("b-1"));
        EnableDirectory(a);
        EnableDirectory(b);
        CapturingLoggerProvider logs = new();

        await using WebApplication hostA = Host(a, logs: logs);
        await using WebApplication hostB = Host(b);
        await hostA.StartAsync();
        await hostB.StartAsync();
        Assert.That(logs.Entries.Select(entry => entry.Message),
            Does.Contain($"Automatic synchronization: on (shared directory, every {SynchronizationSettings.DefaultIntervalSeconds} seconds)"));

        // Initial cycles publish each installation's history; the next periodic cycle discovers the other's.
        await Task.WhenAll(CycleAsync(hostA), CycleAsync(hostB));
        SynchronizationRuntimeSnapshot second = (await Task.WhenAll(CycleAsync(hostA), CycleAsync(hostB)))[1];
        Assert.That(second.State, Is.EqualTo(SynchronizationState.Waiting));
        Assert.That(Crafts(hostA), Is.EquivalentTo(new[] { "a-1", "a-2", "b-1" }));
        Assert.That(Crafts(hostB), Is.EquivalentTo(new[] { "a-1", "a-2", "b-1" }));
        Assert.That(second.NextAttemptAt, Is.EqualTo(_clock.Now + Interval),
            "Importing remote batches does not trigger another cycle.");

        // A local SavedVariables import that changes history triggers a cycle sooner than the periodic one.
        SynchronizationRuntimeStatus statusA = Status(hostA);
        CompanionImportResult imported = await hostA.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
        Assert.That(imported.InsertedCrafts, Is.EqualTo(1));
        DateTimeOffset now = _clock.Now;
        await statusA.WaitForAsync(snapshot => snapshot.NextAttemptAt < now + Interval, _timeout.Token);
        SynchronizationRuntimeSnapshot published = await CycleAsync(hostA);
        Assert.That(published.LastAttemptAt, Is.LessThan(now + Interval));
        Assert.That(published.LastSummary!.PublishedChanges, Is.GreaterThan(0));
        Assert.That(published.UnpublishedChanges, Is.Zero);

        // Replaying the same import changes nothing and requests nothing.
        await hostA.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
        await CycleAsync(hostB);
        Assert.That(Crafts(hostB), Has.Length.EqualTo(4));
        await CycleAsync(hostB);
        Assert.That(Crafts(hostB), Has.Length.EqualTo(4), "Repeated synchronization never duplicates crafts.");
        Assert.That(Status(hostA).Current.Problem, Is.EqualTo(SynchronizationProblem.None));
        Assert.That(logs.Entries.Where(entry => entry.Level >= LogLevel.Warning), Is.Empty);
        Assert.That(logs.Entries.Count(entry => entry.Event.Id == 6109 && entry.Level == LogLevel.Information),
            Is.LessThanOrEqualTo(3), "No-op cycles do not flood normal output.");
    }

    [Test]
    public async Task MissingConnectionReportsConfigurationRequiredAndKeepsTheHostRunning()
    {
        ApplicationPaths a = Installation("a");
        Enable(a, new() { Enabled = true, Provider = SynchronizationProvider.OneDrive });
        await using WebApplication app = Host(a);
        await app.StartAsync();
        SynchronizationRuntimeSnapshot snapshot = await CycleAsync(app);
        Assert.That(snapshot.State, Is.EqualTo(SynchronizationState.ConfigurationRequired));
        Assert.That(snapshot.Problem, Is.EqualTo(SynchronizationProblem.ConfigurationRequired));
        Assert.That(snapshot.NextAttemptAt, Is.GreaterThanOrEqualTo(_clock.Now + TimeSpan.FromHours(1)));
        CompanionImportResult imported = await app.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
        Assert.That(imported.InsertedCrafts, Is.EqualTo(1), "Local imports continue.");
        Assert.That(_graph.Requests, Is.Empty);
        Assert.That(_identity.DeviceCodeRequests, Is.Zero);
    }

    [Test]
    public async Task ExpiredCredentialsRequireExplicitSignInAndRecoverAfterIt()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "enable")).Exit, Is.EqualTo(ExitCodes.Success));
        _caches["a"] = new MemoryTokenCache();
        int signIns = _identity.DeviceCodeRequests;
        CapturingLoggerProvider logs = new();

        await using WebApplication app = Host(a, Environment(a), logs);
        await app.StartAsync();
        SynchronizationRuntimeSnapshot failed = await CycleAsync(app);
        Assert.That(failed.State, Is.EqualTo(SynchronizationState.AuthenticationRequired));
        Assert.That(failed.Problem, Is.EqualTo(SynchronizationProblem.AuthenticationRequired));
        Assert.That(_identity.DeviceCodeRequests, Is.EqualTo(signIns), "No interactive sign-in starts in the background.");
        Assert.That(logs.Entries.Single(entry => entry.Level == LogLevel.Warning).Message,
            Does.Contain("sync onedrive login"));

        // The explicit sign-in while serve runs is picked up without a restart and without waiting out the hold.
        (int exit, string output) = await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        _clock.Advance(new SynchronizationSchedulePolicy().ConfigurationPoll);
        DateTimeOffset polled = _clock.Now;
        await Status(app).WaitForAsync(snapshot => snapshot.NextAttemptAt < polled + TimeSpan.FromMinutes(1), _timeout.Token);
        SynchronizationRuntimeSnapshot recovered = await CycleAsync(app);
        Assert.That(recovered.State, Is.EqualTo(SynchronizationState.Waiting));
        Assert.That(recovered.LastSummary!.PublishedBatches, Is.EqualTo(1));
        Assert.That(recovered.ConsecutiveFailures, Is.Zero);
        Assert.That(logs.Entries.Select(entry => entry.Message), Does.Contain("Automatic synchronization resumed."));
        Assert.That(logs.Entries.Select(entry => entry.Message),
            Has.None.Contains(FakeGraph.SecretMarker).And.None.Contains("Bearer").And.None.Contains(a.DataDirectory));
    }

    [Test]
    public async Task ThrottlingBacksOffForTheRequiredDelayAndTriggersCannotBypassIt()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "enable")).Exit, Is.EqualTo(ExitCodes.Success));
        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.TooManyRequests, "activityLimitReached", TimeSpan.FromMinutes(10));

        await using WebApplication app = Host(a);
        await app.StartAsync();
        SynchronizationRuntimeSnapshot throttled = await CycleAsync(app);
        Assert.That(throttled.State, Is.EqualTo(SynchronizationState.Backoff));
        Assert.That(throttled.Problem, Is.EqualTo(SynchronizationProblem.Throttled));
        Assert.That(throttled.NextAttemptAt, Is.EqualTo(throttled.LastAttemptAt + TimeSpan.FromMinutes(10)));

        SynchronizationRuntimeSnapshot before = Status(app).Current;
        await app.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
        SynchronizationRuntimeSnapshot triggered = await Status(app).WaitForAsync(
            snapshot => !ReferenceEquals(snapshot, before), _timeout.Token);
        Assert.That(triggered.NextAttemptAt, Is.EqualTo(throttled.NextAttemptAt), "A local import does not bypass backoff.");

        _graph.Intercept = null;
        SynchronizationRuntimeSnapshot recovered = await CycleAsync(app);
        Assert.That(recovered.LastAttemptAt, Is.EqualTo(throttled.NextAttemptAt));
        Assert.That(recovered.State, Is.EqualTo(SynchronizationState.Waiting));
        Assert.That(recovered.ConsecutiveFailures, Is.Zero);
        Assert.That(recovered.LastSummary!.PublishedChanges, Is.GreaterThan(0));
        Assert.That(recovered.UnpublishedChanges, Is.Zero);
    }

    [Test]
    public async Task ShutdownCancelsRemoteRequestsAndRestartResumesThePreparedPublication()
    {
        ApplicationPaths a = Installation("a"), b = Installation("b");
        Seed(a, Craft("a-1"), Craft("a-2"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "enable")).Exit, Is.EqualTo(ExitCodes.Success));
        GatedHandler gate = new(_graph);
        OneDriveEnvironment gated = Environment(a, () => new HttpClient(gate, disposeHandler: false));

        await using (WebApplication app = Host(a, gated))
        {
            await app.StartAsync();
            gate.Block = false;
            Assert.That((await CycleAsync(app)).LastSummary!.PublishedBatches, Is.EqualTo(1));
            await app.Services.GetRequiredService<CompanionRuntimeImports>()
                .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
            gate.Block = true;
            SynchronizationRuntimeSnapshot waiting = await Status(app).WaitForAsync(
                s => s.NextAttemptAt < _clock.Now + Interval, _timeout.Token);
            _clock.AdvanceTo(waiting.NextAttemptAt!.Value);
            await gate.Entered.Task.WaitAsync(_timeout.Token);
            Assert.That(Status(app).Current.State, Is.EqualTo(SynchronizationState.Running));

            // Analytical reads stay responsive while a remote upload is blocked.
            Assert.That(app.Services.GetRequiredService<Store>().ReadStatus().TotalCraftCount, Is.EqualTo(3));
            await app.StopAsync(_timeout.Token);
            Assert.That(gate.Canceled, Is.True, "The blocked request observed cancellation.");
            Assert.That(Status(app).Current.State, Is.EqualTo(SynchronizationState.Stopping));
        }
        SyncStatus interrupted = SynchronizationService.ReadStatus(a.SynchronizationDirectory);
        Assert.That(interrupted.Publications.Single().HasPendingPublication, Is.True, "The prepared batch survives shutdown.");

        gate.Block = false;
        await using (WebApplication restarted = Host(a, gated))
        {
            await restarted.StartAsync();
            SynchronizationRuntimeSnapshot resumed = await CycleAsync(restarted);
            Assert.That(resumed.State, Is.EqualTo(SynchronizationState.Waiting));
            Assert.That(resumed.LastSummary!.PublishedBatches, Is.EqualTo(1));
            Assert.That(resumed.PendingPublications, Is.Zero);
            await restarted.StopAsync(_timeout.Token);
        }
        Assert.That((await Run(b, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(b, "sync", "onedrive", "run")).Output, Does.Contain("crafts inserted 3"));
    }

    [Test]
    public async Task ConnectionChangesAreRejectedWhileACycleIsRunning()
    {
        ApplicationPaths a = Installation("a");
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        string connection = Path.Combine(a.OneDriveDirectory, "connection.json");
        byte[] before = await File.ReadAllBytesAsync(connection);
        using (SynchronizationService.AcquireStateLock(a.SynchronizationDirectory))
        {
            (int exit, string output) = await Run(a, "sync", "onedrive", "logout");
            Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
            Assert.That(output, Does.Contain("synchronization cycle is running").And.Contain("serve"));
            (exit, output) = await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId, "--full-drive");
            Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        }
        Assert.That(await File.ReadAllBytesAsync(connection), Is.EqualTo(before), "The connection was not changed.");
        Assert.That((await Run(a, "sync", "onedrive", "logout")).Exit, Is.EqualTo(ExitCodes.Success));
    }

    private async Task<SynchronizationRuntimeSnapshot> CycleAsync(WebApplication app)
    {
        SynchronizationRuntimeStatus status = Status(app);
        SynchronizationRuntimeSnapshot waiting = await status.WaitForAsync(
            snapshot => snapshot.NextAttemptAt is not null && snapshot.State != SynchronizationState.Running, _timeout.Token);
        long attempts = waiting.Attempts;
        _clock.AdvanceTo(waiting.NextAttemptAt!.Value);
        return await status.WaitForAsync(
            snapshot => snapshot.Attempts > attempts && snapshot.State != SynchronizationState.Running, _timeout.Token);
    }

    private static SynchronizationRuntimeStatus Status(WebApplication app) =>
        app.Services.GetRequiredService<SynchronizationRuntimeStatus>();

    private WebApplication Host(ApplicationPaths paths, OneDriveEnvironment? oneDrive = null, CapturingLoggerProvider? logs = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new()
        {
            Args = [],
            ApplicationName = typeof(CompanionCommandApp).Assembly.GetName().Name
        });
        CompanionRuntimeConfiguration configuration = CompanionRuntimeConfiguration.Resolve(paths, new CompanionSettingsStore(paths));
        builder.ConfigureCompanionHost(configuration);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        if (logs is not null)
            builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton<SynchronizationClock>(_clock);
        builder.Services.AddSingleton(oneDrive ?? Environment(paths));
        builder.Services.AddArtisanLogbookCompanion(paths, configuration);
        return builder.Build();
    }

    private void EnableDirectory(ApplicationPaths paths) =>
        Enable(paths, new() { Enabled = true, Provider = SynchronizationProvider.Directory, Directory = _shared });

    private static void Enable(ApplicationPaths paths, SynchronizationSettings synchronization)
    {
        CompanionSettingsStore store = new(paths);
        SettingsLoadResult loaded = store.Load();
        CompanionSettings current = loaded.Settings ?? CompanionSettings.ForRoots();
        store.Save(current with { Monitoring = current.Monitoring with { Enabled = false }, Synchronization = synchronization },
            expected: loaded);
    }

    private ApplicationPaths Installation(string name)
    {
        string data = Path.Combine(_directory, name);
        Directory.CreateDirectory(data);
        ApplicationPaths paths = new(CompanionPlatform.Linux, data, data, null, _directory, data);
        CompanionSettingsStore store = new(paths);
        store.Save(CompanionSettings.ForRoots() with { Monitoring = new() { Enabled = false } });
        return paths;
    }

    private OneDriveEnvironment Environment(ApplicationPaths paths, Func<HttpClient>? http = null)
    {
        string name = Path.GetFileName(paths.DataDirectory);
        if (!_caches.TryGetValue(name, out MemoryTokenCache? cache))
            _caches[name] = cache = new MemoryTokenCache();
        return new OneDriveEnvironment
        {
            TokenCache = _ => _caches[name],
            AuthenticationOptions = _identity.Options,
            HttpClient = http ?? (() => new HttpClient(_graph, disposeHandler: false)),
            ConfigureStorage = options => options with { GraphBaseAddress = _graph.BaseAddress, Delay = (_, _) => Task.CompletedTask }
        };
    }

    private static CraftObservation Craft(string id) =>
        new(new("opaque:origin", id), Retail, new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero), 7, new("character:Test"));

    private static void Seed(ApplicationPaths paths, params CraftObservation[] crafts)
    {
        using Store store = new(paths.ResolveDatabase(null));
        Assert.That(store.WriteBatch(new(crafts, CraftDimensions.Empty)).IsSuccessful, Is.True);
    }

    private static string[] Crafts(WebApplication app) =>
        [.. app.Services.GetRequiredService<Store>().ReadAll().Select(craft => craft.Identity.Observation)];

    private async Task<(int Exit, string Output)> Run(ApplicationPaths paths, params string[] args)
    {
        TestConsole console = new();
        console.Profile.Width = 1000;
        int exit = await CompanionCommandApp.Create(console, paths, installationHints: [], oneDrive: Environment(paths)).RunAsync(args);
        return (exit, console.Output);
    }

    /// <summary>Holds remote uploads until cancelled, emulating a slow or stalled network.</summary>
    private sealed class GatedHandler(HttpMessageHandler inner) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner = new(inner, disposeHandler: false);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _block = true;
        private volatile bool _canceled;

        public bool Block { get => _block; set => _block = value; }
        public bool Canceled => _canceled;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Block && request.Method == HttpMethod.Put)
            {
                Entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    _canceled = true;
                    throw;
                }
            }
            return await _inner.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>A deterministic clock: waits complete only when the test advances time past their absolute deadline.</summary>
internal sealed class ManualClock(DateTimeOffset start) : SynchronizationClock
{
    private readonly object _gate = new();
    private readonly List<(DateTimeOffset Deadline, TaskCompletionSource Done)> _waiters = [];
    private DateTimeOffset _now = start;

    public override DateTimeOffset Now
    {
        get
        {
            lock (_gate)
                return _now;
        }
    }

    public override Task WaitUntilAsync(DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (deadline <= _now)
                return Task.CompletedTask;
            TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((deadline, done));
            cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
            return done.Task;
        }
    }

    public void Advance(TimeSpan by) => AdvanceTo(Now + by);

    public void AdvanceTo(DateTimeOffset time)
    {
        List<TaskCompletionSource> due;
        lock (_gate)
        {
            if (time > _now)
                _now = time;
            due = [.. _waiters.Where(waiter => waiter.Deadline <= _now).Select(waiter => waiter.Done)];
            _waiters.RemoveAll(waiter => waiter.Deadline <= _now);
        }
        foreach (TaskCompletionSource done in due)
            done.TrySetResult();
    }
}
