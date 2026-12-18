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
using Microsoft.Extensions.Hosting;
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

    [Test]
    public void ExplicitRequestsCoalesceSkipTheTriggerDelayAndRespectSpacing()
    {
        SynchronizationSchedule schedule = new(Policy, Interval);
        schedule.Start(Start);
        schedule.Begin();
        schedule.Succeeded(Start);
        schedule.RequestNow(Start + TimeSpan.FromSeconds(1));
        schedule.RequestNow(Start + TimeSpan.FromSeconds(20));
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + Policy.MinimumSpacing), "Spacing from the last cycle still applies.");
        schedule.Begin();
        Assert.That(schedule.Pending, Is.False, "One cycle serves every coalesced request.");
        schedule.Succeeded(Start + TimeSpan.FromMinutes(1));
        DateTimeOffset later = Start + TimeSpan.FromMinutes(2);
        schedule.RequestNow(later);
        Assert.That(schedule.NextAttempt, Is.EqualTo(later), "No trigger delay once spacing has passed.");
    }

    [Test]
    public void ExplicitRequestsNeverBypassBackoffProviderDeadlinesOrHolds()
    {
        SynchronizationSchedule schedule = new(Policy, Interval);
        schedule.Start(Start);
        schedule.Begin();
        schedule.Retry(Start, TimeSpan.FromMinutes(10));
        schedule.RequestNow(Start + TimeSpan.FromSeconds(1));
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + TimeSpan.FromMinutes(10)));
        Assert.That(schedule.RequiredUntil, Is.EqualTo(Start + TimeSpan.FromMinutes(10)));

        schedule.Begin();
        DateTimeOffset failed = Start + TimeSpan.FromMinutes(10);
        schedule.Hold(failed);
        schedule.RequestNow(failed + TimeSpan.FromSeconds(1));
        Assert.That(schedule.NextAttempt, Is.EqualTo(failed + Policy.InterventionRetry));
    }

    [Test]
    public void ADestinationChangeClearsFailuresButKeepsSpacingAndASameDestinationProviderDeadline()
    {
        SynchronizationSchedule schedule = new(Policy, Interval);
        schedule.Start(Start);
        schedule.Begin();
        schedule.Retry(Start, TimeSpan.FromMinutes(10));
        schedule.Reset(Start + TimeSpan.FromSeconds(5), keepUntil: Start + TimeSpan.FromMinutes(10));
        Assert.That((schedule.ConsecutiveFailures, schedule.Held), Is.EqualTo((0, false)));
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + TimeSpan.FromMinutes(10)), "Retry-After of the same destination is kept.");

        schedule.Reset(Start + TimeSpan.FromSeconds(5), keepUntil: null);
        Assert.That(schedule.RequiredUntil, Is.Null);
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + Policy.MinimumSpacing), "Spacing from the failed cycle still applies.");

        schedule.Hold(Start + TimeSpan.FromMinutes(1));
        schedule.Reset(Start + TimeSpan.FromMinutes(2), keepUntil: null);
        Assert.That(schedule.Held, Is.False);
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + TimeSpan.FromMinutes(2) + Policy.TriggerDelay));
    }

    [Test]
    public void IntervalChangesReanchorOnTheLastSuccessButLeaveBackoffAlone()
    {
        SynchronizationSchedule schedule = new(Policy, Interval);
        schedule.Start(Start);
        schedule.Begin();
        schedule.Succeeded(Start);
        schedule.ChangeInterval(TimeSpan.FromMinutes(2));
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + TimeSpan.FromMinutes(2)));
        schedule.ChangeInterval(TimeSpan.FromHours(1));
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + TimeSpan.FromHours(1)));

        schedule.Begin();
        schedule.Retry(Start + TimeSpan.FromMinutes(5), null);
        DateTimeOffset backoff = schedule.NextAttempt;
        schedule.ChangeInterval(TimeSpan.FromMinutes(1));
        Assert.That(schedule.NextAttempt, Is.EqualTo(backoff));
    }

    [Test]
    public void AProviderDeadlineFromASupersededAttemptStillGovernsItsDestination()
    {
        SynchronizationSchedule schedule = new(Policy, Interval);
        schedule.Start(Start);
        schedule.Begin();
        schedule.Superseded(Start + TimeSpan.FromSeconds(10));
        schedule.Require(Start + TimeSpan.FromMinutes(20));
        schedule.RequestNow(Start + TimeSpan.FromSeconds(10));
        Assert.That((schedule.NextAttempt, schedule.RequiredUntil, schedule.ConsecutiveFailures),
            Is.EqualTo((Start + TimeSpan.FromMinutes(20), (DateTimeOffset?)(Start + TimeSpan.FromMinutes(20)), 0)));
        schedule.Require(Start + TimeSpan.FromMinutes(5));
        Assert.That(schedule.NextAttempt, Is.EqualTo(Start + TimeSpan.FromMinutes(20)), "An earlier deadline never shortens it.");
    }

    [Test]
    public void ASupersededCycleKeepsFailureStateAndAppliesOnlySpacing()
    {
        SynchronizationSchedule schedule = new(Policy, Interval);
        schedule.Start(Start);
        schedule.Begin();
        schedule.Retry(Start, TimeSpan.FromMinutes(10));
        int failures = schedule.ConsecutiveFailures;
        DateTimeOffset backoff = schedule.NextAttempt;
        schedule.Begin();
        schedule.Superseded(Start + TimeSpan.FromSeconds(1));
        Assert.That(schedule.ConsecutiveFailures, Is.EqualTo(failures));
        Assert.That(schedule.NextAttempt, Is.EqualTo(backoff));

        SynchronizationSchedule fresh = new(Policy, Interval);
        fresh.Start(Start);
        fresh.Begin();
        fresh.Superseded(Start + TimeSpan.FromMinutes(1));
        fresh.RequestNow(Start + TimeSpan.FromMinutes(1));
        Assert.That(fresh.NextAttempt, Is.EqualTo(Start + TimeSpan.FromMinutes(1) + Policy.MinimumSpacing));
    }
}

[TestFixture]
public sealed partial class AutomaticSynchronizationTests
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
    private Action<ApplicationPaths>? _onTokenCache;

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
        _onTokenCache = null;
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
    public async Task SigningInIsEnoughForServeToSynchronize()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        (int exit, string output) = await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Automatic synchronization: on (OneDrive, every 300 seconds)")
            .And.Contain("nothing was synchronized now").And.Contain("picks up the connection without a restart"));
        Assert.That(Saved(a), Is.Null, "Signing in writes no settings; the connection supplies the default.");
        Assert.That(DurableSyncFiles(a), Is.Empty, "Signing in does not synchronize.");
        Assert.That((await Run(a, "sync", "status")).Output, Does.Contain("Automatic synchronization: on (OneDrive"));

        await using WebApplication app = Host(a);
        await app.StartAsync();
        Assert.That(Status(app).Current.Source, Is.EqualTo(SynchronizationPreferenceSource.OneDriveConnection));
        SynchronizationRuntimeSnapshot synchronized = await CycleAsync(app);
        Assert.That(synchronized.State, Is.EqualTo(SynchronizationState.Waiting));
        Assert.That(synchronized.LastSummary!.PublishedBatches, Is.EqualTo(1));
        SynchronizationRuntimeSnapshot idle = await CycleAsync(app);
        Assert.That((idle.State, idle.LastSummary!.PublishedBatches, idle.LastSummary.ImportedBatches),
            Is.EqualTo((SynchronizationState.Waiting, 0, 0)), "Repeated cycles without changes are no-ops.");
    }

    [Test]
    public async Task AnInstallationWithoutADestinationMakesNoRemoteRequests()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        await using WebApplication app = Host(a);
        await app.StartAsync();
        SynchronizationRuntimeStatus status = app.Services.GetRequiredService<SynchronizationRuntimeStatus>();
        _clock.Advance(TimeSpan.FromDays(1));
        await app.StopAsync();
        Assert.That((status.Current.State, status.Current.Source),
            Is.EqualTo((SynchronizationState.Disabled, SynchronizationPreferenceSource.Default)));
        Assert.That(status.Current.Attempts, Is.Zero);
        Assert.That(_graph.Requests, Is.Empty);
        Assert.That(_identity.DeviceCodeRequests, Is.Zero);
    }

    [Test]
    public async Task ExplicitlyDisabledSynchronizationSurvivesSigningInAgainUntilReEnabled()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "enable", "--interval", "600", "--target-batch-mib", "16")).Exit,
            Is.EqualTo(ExitCodes.Success));
        (int exit, string output) = await Run(a, "sync", "disable");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(File.Exists(Path.Combine(a.OneDriveDirectory, "connection.json")), Is.True, "Disabling keeps the connection.");

        // Reauthentication, including a change of authorization mode, is a recovery action and keeps the choice.
        foreach (string[] login in new[] { new[] { "--client-id", _identity.ClientId }, ["--client-id", _identity.ClientId, "--full-drive"] })
        {
            (exit, output) = await Run(a, ["sync", "onedrive", "login", .. login]);
            Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
            Assert.That(output, Does.Contain("remains off").And.Contain("sync onedrive enable"));
        }
        Assert.That((Saved(a)!.Enabled, Saved(a)!.IntervalSeconds, Saved(a)!.TargetBatchMebibytes), Is.EqualTo(((bool?)false, 600, 16)));
        await using (WebApplication app = Host(a))
        {
            await app.StartAsync();
            _clock.Advance(TimeSpan.FromDays(1));
            Assert.That((Status(app).Current.State, Status(app).Current.Source),
                Is.EqualTo((SynchronizationState.Disabled, SynchronizationPreferenceSource.Saved)));
            await app.StopAsync();
        }
        Assert.That(DurableSyncFiles(a), Is.Empty, "No synchronization while disabled.");

        (exit, output) = await Run(a, "sync", "onedrive", "enable");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That((Saved(a)!.Enabled, Saved(a)!.IntervalSeconds, Saved(a)!.TargetBatchMebibytes), Is.EqualTo(((bool?)true, 600, 16)));
        int signIns = _identity.DeviceCodeRequests;
        await using (WebApplication app = Host(a))
        {
            await app.StartAsync();
            SynchronizationRuntimeSnapshot resumed = await CycleAsync(app);
            Assert.That((resumed.State, resumed.Interval), Is.EqualTo((SynchronizationState.Waiting, TimeSpan.FromSeconds(600))));
            Assert.That(resumed.LastSummary!.PublishedBatches, Is.EqualTo(1));
        }
        Assert.That(_identity.DeviceCodeRequests, Is.EqualTo(signIns), "Re-enabling needs no new sign-in.");
    }

    [Test]
    public async Task SigningInOrOutNeverChangesAChosenDirectory()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        await InitializeSharedAsync();
        EnableDirectory(a);
        SynchronizationSettings chosen = Saved(a)!;
        (int exit, string output) = await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("shared directory").And.Contain("sync onedrive enable"));
        Assert.That(Saved(a), Is.EqualTo(chosen));

        await using (WebApplication app = Host(a))
        {
            await app.StartAsync();
            Assert.That(Status(app).Current.Provider, Is.EqualTo(SynchronizationProvider.Directory));
            Assert.That((await CycleAsync(app)).LastSummary!.PublishedBatches, Is.EqualTo(1));
        }
        Assert.That(_graph.Paths(), Is.Empty, "OneDrive is not used while a directory is chosen.");

        (exit, output) = await Run(a, "sync", "onedrive", "logout");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("shared directory").And.Contain("is unchanged"));
        Assert.That(Saved(a), Is.EqualTo(chosen));
    }

    [Test]
    public async Task LogoutStopsOneDriveSynchronizationAndKeepsAllProgress()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "enable", "--interval", "600")).Exit, Is.EqualTo(ExitCodes.Success));
        GatedHandler gate = new(_graph);
        await using (WebApplication app = Host(a, Environment(a, () => new HttpClient(gate, disposeHandler: false))))
        {
            // The first cycle publishes; the second is interrupted mid-upload, leaving a prepared publication.
            await app.StartAsync();
            gate.Block = false;
            Assert.That((await CycleAsync(app)).LastSummary!.PublishedBatches, Is.EqualTo(1));
            await app.Services.GetRequiredService<CompanionRuntimeImports>()
                .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
            gate.Block = true;
            SynchronizationRuntimeSnapshot waiting = await Status(app).WaitForAsync(
                snapshot => snapshot.NextAttemptAt < _clock.Now + TimeSpan.FromSeconds(600), _timeout.Token);
            _clock.AdvanceTo(waiting.NextAttemptAt!.Value);
            await gate.Entered.Task.WaitAsync(_timeout.Token);
            await app.StopAsync(_timeout.Token);
        }
        Assert.That(SynchronizationService.ReadStatus(a.SynchronizationDirectory).Publications.Single().HasPendingPublication, Is.True);
        string before = Checkpoints(a);
        IReadOnlyList<string> remote = _graph.Paths();

        (int exit, string output) = await Run(a, "sync", "onedrive", "logout");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Automatic OneDrive synchronization is off").And.Contain("Signing in again turns it back on"));
        Assert.That((Saved(a)!.Provider, Saved(a)!.Enabled, Saved(a)!.IntervalSeconds),
            Is.EqualTo(((SynchronizationProvider?)SynchronizationProvider.OneDrive, (bool?)null, 600)));
        Assert.That(Checkpoints(a), Is.EqualTo(before), "Checkpoints and prepared publications are kept.");
        Assert.That(_graph.Paths(), Is.EqualTo(remote), "Remote history is never deleted.");
        await using (WebApplication app = Host(a))
        {
            await app.StartAsync();
            _clock.Advance(TimeSpan.FromDays(1));
            Assert.That(Status(app).Current.State, Is.EqualTo(SynchronizationState.Disabled));
            await app.StopAsync();
        }
        Assert.That(_graph.Paths(), Is.EqualTo(remote));

        // A fresh sign-in after signing out (not after 'sync disable') resumes with the saved interval and checkpoints.
        gate.Block = false;
        (exit, output) = await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId);
        Assert.That(output, Does.Contain("Automatic synchronization: on (OneDrive, every 600 seconds)"));
        await using (WebApplication app = Host(a))
        {
            await app.StartAsync();
            SynchronizationRuntimeSnapshot resumed = await CycleAsync(app);
            Assert.That((resumed.State, resumed.LastSummary!.PublishedBatches, resumed.PendingPublications),
                Is.EqualTo((SynchronizationState.Waiting, 1, 0)), "The prepared publication completes.");
        }
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "Injects a settings write failure through Unix directory permissions.")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task LogoutIsNotPerformedWhenItsPreferenceCannotBeSaved()
    {
        ApplicationPaths a = Installation("a");
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "enable")).Exit, Is.EqualTo(ExitCodes.Success));
        Directory.CreateDirectory(a.SynchronizationDirectory);
        string connection = Path.Combine(a.OneDriveDirectory, "connection.json");
        byte[] before = await File.ReadAllBytesAsync(connection);
        byte[]? cache = _caches["a"].Data;
        UnixFileMode mode = File.GetUnixFileMode(a.DataDirectory);
        File.SetUnixFileMode(a.DataDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            try
            {
                File.WriteAllText(Path.Combine(a.DataDirectory, "probe"), "");
                Assert.Ignore("Directory permissions are not enforced for this user.");
            }
            catch (UnauthorizedAccessException)
            {
            }
            (int exit, string output) = await Run(a, "sync", "onedrive", "logout");
            Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
            Assert.That(output, Does.Contain("Not signed out").And.Contain("were not changed"));
        }
        finally
        {
            File.SetUnixFileMode(a.DataDirectory, mode);
        }
        Assert.That(await File.ReadAllBytesAsync(connection), Is.EqualTo(before));
        Assert.That(_caches["a"].Data, Is.EqualTo(cache), "Credentials are untouched.");
        Assert.That(Saved(a)!.Enabled, Is.True, "No contradictory state: still connected and enabled.");
        Assert.That((await Run(a, "sync", "onedrive", "logout")).Exit, Is.EqualTo(ExitCodes.Success), "Retrying succeeds.");
    }

    [Test]
    public async Task TwoHostedInstallationsConvergeWhileImportingLocally()
    {
        ApplicationPaths a = Installation("a"), b = Installation("b");
        Seed(a, Craft("a-1"), Craft("a-2"));
        Seed(b, Craft("b-1"));
        await InitializeSharedAsync();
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
    public async Task ReplacedOneDriveAppFolderRequiresInterventionWithoutWritingToTheReplacement()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit,
            Is.EqualTo(ExitCodes.Success));
        _graph.ReplaceAppFolder();
        string[] before = [.. _graph.Paths()];

        await using WebApplication app = Host(a);
        await app.StartAsync();
        SynchronizationRuntimeSnapshot result = await CycleAsync(app);
        Assert.That((result.State, result.Problem),
            Is.EqualTo((SynchronizationState.InterventionRequired, SynchronizationProblem.RootUnavailable)));
        Assert.That(result.NextAttemptAt, Is.EqualTo(result.LastAttemptAt!.Value + TimeSpan.FromHours(1)));
        Assert.That(_graph.Paths(), Is.EquivalentTo(before));
    }

    [Test]
    public async Task UnavailableDirectoryAndMissingNamespaceAreRetriedWithoutReinitializing()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        await InitializeSharedAsync();
        EnableDirectory(a);

        await using WebApplication app = Host(a);
        await app.StartAsync();
        SynchronizationRuntimeSnapshot initial = await CycleAsync(app);
        Assert.That(initial.LastSummary!.PublishedBatches, Is.EqualTo(1));

        string disconnected = _shared + ".disconnected";
        Directory.Move(_shared, disconnected);
        SynchronizationRuntimeSnapshot unavailable = await CycleAsync(app);
        Assert.That((unavailable.State, unavailable.Problem),
            Is.EqualTo((SynchronizationState.Backoff, SynchronizationProblem.RootUnavailable)));
        Assert.That(unavailable.LastAttemptAt, Is.Not.Null);
        Assert.That(unavailable.NextAttemptAt, Is.Not.Null);
        Assert.That(unavailable.NextAttemptAt!.Value, Is.GreaterThan(unavailable.LastAttemptAt!.Value));

        CompanionImportResult imported = await app.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
        Assert.That(imported.InsertedCrafts, Is.EqualTo(1), "Local history continues while the share is unavailable.");

        Directory.CreateDirectory(_shared);
        SynchronizationRuntimeSnapshot missingMarker = await CycleAsync(app);
        Assert.That((missingMarker.State, missingMarker.Problem),
            Is.EqualTo((SynchronizationState.Backoff, SynchronizationProblem.NamespaceUnavailable)));
        Assert.That(Directory.EnumerateFileSystemEntries(_shared), Is.Empty,
            "A previously bound collection is never recreated when its marker is absent.");

        Directory.Delete(_shared);
        Directory.Move(disconnected, _shared);
        SynchronizationRuntimeSnapshot recovered = await CycleAsync(app);
        Assert.That(recovered.State, Is.EqualTo(SynchronizationState.Waiting));
        Assert.That(recovered.LastSummary!.PublishedChanges, Is.GreaterThan(0));
        Assert.That(recovered.ConsecutiveFailures, Is.Zero);
        Assert.That(Crafts(app), Is.EquivalentTo(new[] { "a-1", "1" }));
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
    public async Task StalledStorageRetainsSynchronizationLockThroughShutdownTimeout()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit,
            Is.EqualTo(ExitCodes.Success));
        UncooperativeHandler gate = new(_graph);
        OneDriveEnvironment gated = Environment(a, () => new HttpClient(gate, disposeHandler: false));
        await using WebApplication app = Host(a, gated);
        await app.StartAsync();
        try
        {
            SynchronizationRuntimeSnapshot waiting = await Status(app).WaitForAsync(
                snapshot => snapshot.NextAttemptAt is not null, _timeout.Token);
            _clock.AdvanceTo(waiting.NextAttemptAt!.Value);
            await gate.Entered.Task.WaitAsync(_timeout.Token);
            Assert.That(Locked(a), Is.True);
            CompanionImportResult imported = await app.Services.GetRequiredService<CompanionRuntimeImports>()
                .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
            Assert.That(imported.InsertedCrafts, Is.EqualTo(1));
            Assert.That(Crafts(app), Has.Length.EqualTo(2));

            using CancellationTokenSource deadline = new(TimeSpan.FromMilliseconds(250));
            Assert.CatchAsync<Exception>(async () => await app.StopAsync(deadline.Token));
            Assert.That(Locked(a), Is.True, "Timed-out storage still owns the synchronization lock.");
            Assert.That(app.Services.GetRequiredService<CompanionApplicationStatus>().Read().LifecycleState,
                Is.EqualTo(CompanionLifecycleState.Failed));
        }
        finally
        {
            gate.Release.TrySetResult();
            while (Locked(a))
                await Task.Delay(20, _timeout.Token);
        }
    }

    [Test]
    public async Task OwnedHostRetainsServicesAndLeaseAfterStalledSynchronizationShutdown()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit,
            Is.EqualTo(ExitCodes.Success));
        UncooperativeHandler gate = new(_graph);
        OneDriveEnvironment gated = Environment(a, () => new HttpClient(gate, disposeHandler: false));
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WebApplication? app = null;
        Store? previousStore = null;
        OwnedHostDisposalProbe probe = new();
        Task running = CompanionHost.RunOwnedAsync(a, () =>
        {
            app = Host(a, gated, configure: services =>
            {
                services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(250));
                services.AddSingleton(_ => probe);
            });
            _ = app.Services.GetRequiredService<OwnedHostDisposalProbe>();
            return app;
        }, _ => ready.TrySetResult());
        try
        {
            await ready.Task.WaitAsync(_timeout.Token);
            WebApplication host = app!;
            SynchronizationRuntimeSnapshot waiting = await Status(host).WaitForAsync(
                snapshot => snapshot.NextAttemptAt is not null, _timeout.Token);
            _clock.AdvanceTo(waiting.NextAttemptAt!.Value);
            await gate.Entered.Task.WaitAsync(_timeout.Token);
            Store store = previousStore = host.Services.GetRequiredService<Store>();
            Assert.That((await host.Services.GetRequiredService<CompanionRuntimeImports>()
                .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1))).InsertedCrafts, Is.EqualTo(1));
            Assert.That(store.ReadStatus().TotalCraftCount, Is.EqualTo(2));

            host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            Assert.That(await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(10), _timeout.Token)), Is.SameAs(running),
                "The entry point reports the shutdown failure within a bounded time.");
            Assert.CatchAsync<Exception>(async () => await running);
            Assert.That(Locked(a), Is.True);
            Assert.Throws<CompanionHostInUseException>(() => CompanionHost.AcquireOwnership(a));
            Assert.ThrowsAsync<CompanionHostInUseException>(async () =>
                await CompanionHost.RunOwnedAsync(a, () => Host(a)));
            Assert.That(probe.Disposed.Task.IsCompleted, Is.False);
            Assert.That(store.ReadStatus().TotalCraftCount, Is.EqualTo(2), "The live worker still owns its services.");
        }
        finally
        {
            gate.Release.TrySetResult();
            await probe.Disposed.Task.WaitAsync(_timeout.Token);
        }

        FileStream? ownership = null;
        while (ownership is null)
        {
            try { ownership = CompanionHost.AcquireOwnership(a); }
            catch (CompanionHostInUseException) { await Task.Delay(20, _timeout.Token); }
        }
        ownership.Dispose();
        Assert.That(Locked(a), Is.False);
        Assert.That(() => previousStore!.ReadStatus(), Throws.TypeOf<ObjectDisposedException>());

        TaskCompletionSource restarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WebApplication? next = null;
        Task restart = CompanionHost.RunOwnedAsync(a, () => next = Host(a), _ => restarted.TrySetResult());
        try
        {
            await restarted.Task.WaitAsync(_timeout.Token);
            Assert.That(Crafts(next!), Has.Length.EqualTo(2));
            SynchronizationRuntimeSnapshot completed = await CycleAsync(next!);
            Assert.That(completed.LastSummary!.PublishedBatches, Is.EqualTo(1));
        }
        finally
        {
            next?.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            await restart.WaitAsync(_timeout.Token);
        }
    }

    [Test]
    public async Task OwnedHostStopsAndReleasesOwnershipWhenStartedCallbackFails()
    {
        ApplicationPaths a = Installation("a");
        InvalidOperationException? failure = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await CompanionHost.RunOwnedAsync(a, () => Host(a), _ => throw new InvalidOperationException("callback failed")));
        Assert.That(failure!.Message, Is.EqualTo("callback failed"));
        FileStream? ownership = null;
        while (ownership is null)
        {
            try { ownership = CompanionHost.AcquireOwnership(a); }
            catch (CompanionHostInUseException) { await Task.Delay(20, _timeout.Token); }
        }
        ownership.Dispose();
    }

    [Test]
    public async Task ConnectionChangesAreRejectedWhileACycleIsRunning()
    {
        ApplicationPaths a = Installation("a");
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        string connection = Path.Combine(a.OneDriveDirectory, "connection.json");
        byte[] before = await File.ReadAllBytesAsync(connection);
        byte[]? cache = _caches["a"].Data;
        int signIns = _identity.DeviceCodeRequests, scopes = _identity.RequestedScopes.Count;
        using (SynchronizationService.AcquireStateLock(a.SynchronizationDirectory))
        {
            (int exit, string output) = await Run(a, "sync", "onedrive", "logout");
            Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
            Assert.That(output, Does.Contain("synchronization cycle is running").And.Contain("serve"));
            (exit, output) = await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId, "--full-drive");
            Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
            Assert.That(output, Does.Contain("no sign-in was started and nothing was changed"));
            Assert.That((await Run(a, "sync", "onedrive", "status")).Exit, Is.EqualTo(ExitCodes.Failed));
        }
        Assert.That(_identity.DeviceCodeRequests, Is.EqualTo(signIns), "A rejected login starts no interactive sign-in.");
        Assert.That(_identity.RequestedScopes, Has.Count.EqualTo(scopes), "A rejected FullDrive login requests no consent.");
        Assert.That(_identity.Consents, Has.None.Contains("Files.ReadWrite.All").And.None.EndsWith(" Files.ReadWrite"));
        Assert.That(_caches["a"].Data, Is.EqualTo(cache), "Cached credentials were not changed.");
        Assert.That(await File.ReadAllBytesAsync(connection), Is.EqualTo(before), "The connection was not changed.");
        Assert.That((await Run(a, "sync", "onedrive", "logout")).Exit, Is.EqualTo(ExitCodes.Success));
    }

    [Test]
    public async Task ConnectionReadsSignInsAndSignOutsAreSerializedByTheSynchronizationLock()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        List<string> outside = [];
        List<(string Operation, int Exit, string Output, int SignIns)> nested = [];
        string current = "";
        bool nesting = false;
        _onTokenCache = paths =>
        {
            // Every connection read, authentication and credential-cache use happens inside the boundary.
            if (!Locked(paths))
                outside.Add(current);
            if (nesting)
                return;
            nesting = true;
            try
            {
                // Concurrent changes started at this moment are rejected without signing in or changing anything.
                foreach (string[] args in new[] { new[] { "sync", "onedrive", "logout" },
                    ["sync", "onedrive", "login", "--client-id", _identity.ClientId, "--full-drive"] })
                {
                    int signIns = _identity.DeviceCodeRequests;
                    (int exit, string output) = Run(paths, args).GetAwaiter().GetResult();
                    nested.Add(($"{current}: {string.Join(' ', args)}", exit, output, _identity.DeviceCodeRequests - signIns));
                }
            }
            finally
            {
                nesting = false;
            }
        };

        foreach (string[] args in new[]
        {
            new[] { "sync", "onedrive", "login", "--client-id", _identity.ClientId },
            ["sync", "onedrive", "login", "--client-id", _identity.ClientId],
            ["sync", "onedrive", "status"],
            ["sync", "onedrive", "run"]
        })
        {
            current = string.Join(' ', args);
            (int exit, string output) = await Run(a, args);
            Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        }
        current = "serve";
        await using (WebApplication app = Host(a))
        {
            await app.StartAsync();
            Assert.That((await CycleAsync(app)).State, Is.EqualTo(SynchronizationState.Waiting),
                "The cycle uses the connection it read under the lock; changes attempted meanwhile were rejected.");
        }
        current = "logout";
        Assert.That((await Run(a, "sync", "onedrive", "logout")).Exit, Is.EqualTo(ExitCodes.Success));

        Assert.That(outside, Is.Empty);
        Assert.That(nested.Select(entry => entry.Operation.Split(':')[0]).Distinct(),
            Is.EquivalentTo(new[] { "sync onedrive login --client-id " + _identity.ClientId, "sync onedrive status",
                "sync onedrive run", "serve", "logout" }));
        foreach ((string operation, int exit, string output, int signIns) in nested)
        {
            Assert.That(exit, Is.EqualTo(ExitCodes.Failed), $"{operation}: {output}");
            Assert.That(output, Does.Contain("nothing was changed").Or.Contain("connection was not changed"), $"{operation}: {output}");
            Assert.That(signIns, Is.Zero, operation);
        }
        Assert.That(_identity.Consents, Has.None.EndsWith(" Files.ReadWrite"), "No concurrent FullDrive consent was requested.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ServerRequiredDelaysReachTheSchedulerBeyondTheBackoffCap(bool asDate)
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        TimeSpan required = TimeSpan.FromHours(2);
        Assert.That(required, Is.GreaterThan(new SynchronizationSchedulePolicy().BackoffCap));
        _graph.Intercept = _ =>
        {
            HttpResponseMessage response = FakeGraph.Error(asDate ? HttpStatusCode.GatewayTimeout : HttpStatusCode.BadGateway, "generalException");
            response.Headers.RetryAfter = asDate
                ? new System.Net.Http.Headers.RetryConditionHeaderValue(_clock.Now + required)
                : new System.Net.Http.Headers.RetryConditionHeaderValue(required);
            return response;
        };

        // One attempt makes the 502/504 the final response, so the required delay crosses the C05 failure boundary.
        await using WebApplication app = Host(a, Environment(a, time: new ClockTime(_clock), maxAttempts: 1));
        await app.StartAsync();
        SynchronizationRuntimeSnapshot failed = await CycleAsync(app);
        Assert.That((failed.State, failed.Problem), Is.EqualTo((SynchronizationState.Backoff, SynchronizationProblem.Server)));
        Assert.That(failed.NextAttemptAt, Is.EqualTo(failed.LastAttemptAt + required), "C05 -> C08 -> C10 keep the required delay.");

        SynchronizationRuntimeSnapshot before = Status(app).Current;
        await app.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
        SynchronizationRuntimeSnapshot triggered = await Status(app).WaitForAsync(
            snapshot => !ReferenceEquals(snapshot, before), _timeout.Token);
        Assert.That(triggered.NextAttemptAt, Is.EqualTo(failed.NextAttemptAt), "A local import cannot bypass the delay.");

        _graph.Intercept = null;
        SynchronizationRuntimeSnapshot recovered = await CycleAsync(app);
        Assert.That((recovered.State, recovered.ConsecutiveFailures, recovered.LastAttemptAt),
            Is.EqualTo((SynchronizationState.Waiting, 0, failed.NextAttemptAt)));

        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.BadGateway, "generalException");
        SynchronizationRuntimeSnapshot again = await CycleAsync(app);
        Assert.That(again.NextAttemptAt - again.LastAttemptAt, Is.EqualTo(new SynchronizationSchedulePolicy().BackoffBase),
            "Success reset the transient backoff.");
        Assert.That(again.ConsecutiveFailures, Is.EqualTo(1));
    }

    [Test]
    public async Task PermanentlyRejectedRequestsWaitForInterventionInsteadOfRepeating()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        int rejected = 0;
        _graph.Intercept = request =>
        {
            if (request.Method != HttpMethod.Post || !request.RequestUri!.AbsolutePath.EndsWith("/createUploadSession", StringComparison.Ordinal))
                return null;
            Interlocked.Increment(ref rejected);
            return FakeGraph.Error(HttpStatusCode.BadRequest, "invalidRequest");
        };
        CapturingLoggerProvider logs = new();

        await using WebApplication app = Host(a, logs: logs);
        await app.StartAsync();
        SynchronizationRuntimeSnapshot failed = await CycleAsync(app);
        Assert.That((failed.State, failed.Problem),
            Is.EqualTo((SynchronizationState.InterventionRequired, SynchronizationProblem.RequestRejected)));
        Assert.That(failed.NextAttemptAt, Is.EqualTo(failed.LastAttemptAt + new SynchronizationSchedulePolicy().InterventionRetry));
        Assert.That(rejected, Is.EqualTo(1), "The provider does not retry a rejected request.");
        Assert.That(logs.Entries.Single(entry => entry.Level == LogLevel.Warning).Message,
            Does.Contain("request-rejected").And.Contain("sync onedrive diagnose"));

        SynchronizationRuntimeSnapshot before = Status(app).Current;
        await app.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
        SynchronizationRuntimeSnapshot triggered = await Status(app).WaitForAsync(
            snapshot => !ReferenceEquals(snapshot, before), _timeout.Token);
        Assert.That(triggered.NextAttemptAt, Is.EqualTo(failed.NextAttemptAt));
        for (int poll = 0; poll < 59; poll++)
            _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.That(rejected, Is.EqualTo(1), "Local imports do not repeat the invalid request.");
        Assert.That(Status(app).Current.Attempts, Is.EqualTo(failed.Attempts));
    }

    [Test]
    public async Task AnUnexpectedSchedulerFailureStopsOnlySynchronizationAndIsReported()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        await InitializeSharedAsync();
        EnableDirectory(a);
        CapturingLoggerProvider logs = new();
        await using WebApplication app = Host(a, logs: logs);
        await app.StartAsync();
        Assert.That((await CycleAsync(app)).State, Is.EqualTo(SynchronizationState.Waiting));

        // Fail outside the synchronization attempt: the scheduler's own wait.
        _clock.FailWaits = new IOException($"/home/secret/{FakeGraph.SecretMarker} Bearer abc");
        SynchronizationRuntimeSnapshot waiting = Status(app).Current;
        _clock.AdvanceTo(waiting.NextAttemptAt ?? _clock.Now);
        SynchronizationRuntimeSnapshot faulted = await Status(app).WaitForAsync(
            snapshot => snapshot.State == SynchronizationState.Faulted, _timeout.Token);
        Assert.That((faulted.Problem, faulted.NextAttemptAt, faulted.Enabled),
            Is.EqualTo((SynchronizationProblem.Unexpected, (DateTimeOffset?)null, true)));
        CapturedLog error = logs.Entries.Single(entry => entry.Level == LogLevel.Error);
        Assert.That(error.Message, Does.Contain("IOException").And.Contain("restarted"));
        Assert.That(logs.Entries.Select(entry => entry.Message),
            Has.None.Contains(FakeGraph.SecretMarker).And.None.Contains("/home/secret").And.None.Contains("Bearer"));

        // The host keeps importing and answering queries; the stopped worker accepts no more triggers.
        _clock.FailWaits = null;
        CompanionImportResult imported = await app.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
        Assert.That(imported.InsertedCrafts, Is.EqualTo(1));
        Assert.That(app.Services.GetRequiredService<Store>().ReadStatus().TotalCraftCount, Is.EqualTo(2));
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.That(Status(app).Current, Is.EqualTo(faulted), "No trigger or timer revives the worker.");

        await app.StopAsync(_timeout.Token);
        await app.StopAsync(_timeout.Token);
        Assert.That(Status(app).Current.NextAttemptAt, Is.Null);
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

    private static SynchronizationSettings? Saved(ApplicationPaths paths) =>
        new CompanionSettingsStore(paths).Load().Settings!.Synchronization;

    /// <summary>Durable synchronization state: everything except the lock file and SQLite's transient shared-memory/WAL files.</summary>
    private static string[] DurableSyncFiles(ApplicationPaths paths) => !Directory.Exists(paths.SynchronizationDirectory) ? [] :
        [.. Directory.EnumerateFiles(paths.SynchronizationDirectory, "*", SearchOption.AllDirectories)
            .Where(file => !file.EndsWith(SynchronizationStateLock.FileName, StringComparison.Ordinal)
                && !file.EndsWith("-shm", StringComparison.Ordinal) && !file.EndsWith("-wal", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];

    private static string Checkpoints(ApplicationPaths paths) => string.Join("\n", DurableSyncFiles(paths)
        .Select(file => $"{Path.GetRelativePath(paths.SynchronizationDirectory, file)}={Convert.ToHexString(File.ReadAllBytes(file))}"));

    private static bool Locked(ApplicationPaths paths)
    {
        try
        {
            using SynchronizationStateLock probe = SynchronizationService.AcquireStateLock(paths.SynchronizationDirectory);
            return false;
        }
        catch (SynchronizationBusyException)
        {
            return true;
        }
    }

    private static SynchronizationRuntimeStatus Status(WebApplication app) =>
        app.Services.GetRequiredService<SynchronizationRuntimeStatus>();

    private WebApplication Host(ApplicationPaths paths, OneDriveEnvironment? oneDrive = null, CapturingLoggerProvider? logs = null,
        bool? synchronization = null, Action<IServiceCollection>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new()
        {
            Args = [],
            ApplicationName = typeof(CompanionCommandApp).Assembly.GetName().Name
        });
        CompanionRuntimeConfiguration configuration = CompanionRuntimeConfiguration.Resolve(paths, new CompanionSettingsStore(paths),
            synchronization: synchronization);
        builder.ConfigureCompanionHost(configuration);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        if (logs is not null)
            builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton<SynchronizationClock>(_clock);
        builder.Services.AddSingleton(oneDrive ?? Environment(paths));
        configure?.Invoke(builder.Services);
        builder.Services.AddArtisanLogbookCompanion(paths, configuration);
        return builder.Build();
    }

    private void EnableDirectory(ApplicationPaths paths) =>
        Enable(paths, new() { Enabled = true, Provider = SynchronizationProvider.Directory, Directory = _shared });

    private async Task InitializeSharedAsync()
    {
        ApplicationPaths initializer = Installation("initializer");
        (int exit, string output) = await Run(initializer, "sync", "directory", "run", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
    }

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

    private OneDriveEnvironment Environment(ApplicationPaths paths, Func<HttpClient>? http = null, TimeProvider? time = null,
        int? maxAttempts = null,
        Func<OneDriveAuthentication, OneDriveAccessMode, CancellationToken, Task<OneDriveAccount>>? browser = null)
    {
        string name = Path.GetFileName(paths.DataDirectory);
        if (!_caches.TryGetValue(name, out MemoryTokenCache? cache))
            _caches[name] = cache = new MemoryTokenCache();
        return new OneDriveEnvironment
        {
            TokenCache = _ =>
            {
                _onTokenCache?.Invoke(paths);
                return _caches[name];
            },
            AuthenticationOptions = _identity.Options,
            DefaultClientId = _identity.ClientId,
            // The fake identity provider has no browser; the device-code grant stands in for the PKCE redirect.
            BrowserSignIn = browser ?? ((authentication, mode, token) =>
                authentication.SignInWithDeviceCodeAsync(mode, (_, _) => Task.CompletedTask, token)),
            HttpClient = http ?? (() => new HttpClient(_graph, disposeHandler: false)),
            ConfigureStorage = options => options with
            {
                GraphBaseAddress = _graph.BaseAddress,
                Delay = (_, _) => Task.CompletedTask,
                TimeProvider = time ?? options.TimeProvider,
                MaxAttempts = maxAttempts ?? options.MaxAttempts
            }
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

    private sealed class UncooperativeHandler(HttpMessageHandler inner) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner = new(inner, disposeHandler: false);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put)
            {
                Entered.TrySetResult();
                await Release.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }

            return await _inner.SendAsync(request, cancellationToken);
        }
    }

    private sealed class OwnedHostDisposalProbe : IAsyncDisposable
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Lets provider Retry-After dates be evaluated against the deterministic test clock.</summary>
internal sealed class ClockTime(ManualClock clock) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => clock.Now;
}

/// <summary>A deterministic clock: waits complete only when the test advances time past their absolute deadline.</summary>
internal sealed class ManualClock(DateTimeOffset start) : SynchronizationClock
{
    private readonly object _gate = new();
    private readonly List<(DateTimeOffset Deadline, TaskCompletionSource Done)> _waiters = [];
    private DateTimeOffset _now = start;
    private Action? _onRead;
    private int _registrations;

    public override DateTimeOffset Now
    {
        get
        {
            DateTimeOffset now;
            lock (_gate)
                now = _now;
            // A one-shot hook that runs on the reading thread, to interleave work at an exact point of the scheduler.
            Interlocked.Exchange(ref _onRead, null)?.Invoke();
            return now;
        }
    }

    /// <summary>Runs once, synchronously, at the next read of <see cref="Now"/>.</summary>
    public void OnNextRead(Action action) => _onRead = action;

    /// <summary>How many waits were registered so far; a scheduler that registered a new wait is idle again.</summary>
    public int Registrations => Volatile.Read(ref _registrations);

    public async Task WaitForRegistrationAsync(int after, CancellationToken cancellationToken)
    {
        while (Registrations <= after)
            await Task.Delay(5, cancellationToken);
    }

    /// <summary>When set, new waits fail with this exception, emulating a scheduler fault.</summary>
    public Exception? FailWaits { get; set; }

    public override Task WaitUntilAsync(DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        if (FailWaits is { } failure)
            return Task.FromException(failure);
        lock (_gate)
        {
            if (deadline <= _now)
                return Task.CompletedTask;
            TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((deadline, done));
            Interlocked.Increment(ref _registrations);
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
