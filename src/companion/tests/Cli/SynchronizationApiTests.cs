using System.Net;
using System.Text;
using System.Text.Json;

using ArtisanLogbook.Cli;
using ArtisanLogbook.ImportService;
using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Runtime;
using ArtisanLogbook.Synchronization;

using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

using NUnit.Framework;

using Tests.OneDrive;

namespace Tests.Cli;

/// <summary>C11 synchronization management through the running Companion's HTTP API.</summary>
public sealed partial class AutomaticSynchronizationTests
{
    private const string StatusPath = "/api/v1/synchronization";
    private const string OneDrivePath = "/api/v1/synchronization/onedrive";
    private const string SignInPath = "/api/v1/synchronization/onedrive/sign-in";

    [Test]
    public async Task StatusIsSafeAndKeepsUnknownProgressUnknown()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        EnableDirectory(a);
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);

        (HttpStatusCode code, string body, JsonElement status) = await Send(http, HttpMethod.Get, StatusPath);
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.Multiple(() =>
        {
            Assert.That(status.GetProperty("state").GetString(), Is.EqualTo("Waiting"));
            Assert.That(status.GetProperty("problem").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(status.GetProperty("provider").GetString(), Is.EqualTo("Directory"));
            Assert.That(status.GetProperty("source").GetString(), Is.EqualTo("Saved"));
            Assert.That(status.GetProperty("preferences").GetProperty("enabled").GetBoolean(), Is.True);
            Assert.That(status.GetProperty("revision").GetString(), Is.Not.Empty);
            Assert.That(status.GetProperty("lastAttempt").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(status.GetProperty("progress").ValueKind, Is.EqualTo(JsonValueKind.Null),
                "No cycle has reported progress yet: unknown, not zero.");
            Assert.That(body, Does.Not.Contain(_shared).And.Not.Contain(_directory).And.Not.Contain("\"directory\""));
        });

        await CycleAsync(app);
        (_, body, status) = await Send(http, HttpMethod.Get, StatusPath);
        JsonElement last = status.GetProperty("lastAttempt");
        Assert.Multiple(() =>
        {
            Assert.That(last.GetProperty("outcome").GetString(), Is.EqualTo("Completed"));
            Assert.That(last.GetProperty("publishedBatches").GetInt32(), Is.EqualTo(1));
            Assert.That(last.GetProperty("blockedStreams").GetInt32(), Is.Zero);
            Assert.That(status.GetProperty("progress").GetProperty("unpublishedChanges").GetInt64(), Is.Zero);
            Assert.That(status.GetProperty("progress").GetProperty("pendingPublications").GetInt32(), Is.Zero);
            Assert.That(status.GetProperty("lastSuccessAt").GetDateTimeOffset(), Is.EqualTo(_clock.Now));
            Assert.That(body, Does.Not.Contain(_shared));
        });
    }

    [Test]
    public async Task PreferencesApplyWithoutRestartAndKeepOtherSettings()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        EnableDirectory(a);
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        await CycleAsync(app);
        string revision = (await Send(http, HttpMethod.Get, StatusPath)).Json.GetProperty("revision").GetString()!;

        (HttpStatusCode code, _, JsonElement disabled) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(revision, false, "Directory", 300, 32));
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((disabled.GetProperty("state").GetString(), disabled.GetProperty("enabled").GetBoolean()),
            Is.EqualTo(("Disabled", false)));
        Assert.That(disabled.GetProperty("nextAttemptAt").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(disabled.GetProperty("revision").GetString(), Is.Not.EqualTo(revision));
        Assert.That(Saved(a), Is.EqualTo(new SynchronizationSettings
        {
            Enabled = false,
            Provider = SynchronizationProvider.Directory,
            Directory = _shared,
            IntervalSeconds = 300,
            TargetBatchMebibytes = 32
        }), "The trusted directory path is kept.");
        Assert.That(new CompanionSettingsStore(a).Load().Settings!.Monitoring.Enabled, Is.False, "Other settings are kept.");

        (code, _, JsonElement stale) = await Send(http, HttpMethod.Put, StatusPath, Preferences(revision, true, "Directory", 600, 32));
        Assert.That((code, stale.GetProperty("code").GetString()), Is.EqualTo((HttpStatusCode.Conflict, "settings-conflict")));
        Assert.That(Status(app).Current.State, Is.EqualTo(SynchronizationState.Disabled), "A rejected update changes nothing.");

        long generation = disabled.GetProperty("configurationGeneration").GetInt64();
        (code, _, JsonElement enabled) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(disabled.GetProperty("revision").GetString()!, true, "Directory", 600, 64));
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(enabled.GetProperty("configurationGeneration").GetInt64(), Is.GreaterThan(generation));
        Assert.That((enabled.GetProperty("state").GetString(), enabled.GetProperty("intervalSeconds").GetInt32(),
            enabled.GetProperty("targetBatchMebibytes").GetInt32()), Is.EqualTo(("Waiting", 600, 64)));
        Assert.That(enabled.GetProperty("progress").ValueKind, Is.EqualTo(JsonValueKind.Object),
            "The destination is unchanged, so its observed progress still applies.");
        SynchronizationRuntimeSnapshot resumed = await CycleAsync(app);
        Assert.That(resumed.State, Is.EqualTo(SynchronizationState.Waiting));
        Assert.That(resumed.NextAttemptAt, Is.EqualTo(_clock.Now + TimeSpan.FromSeconds(600)));

        string current = (await Send(http, HttpMethod.Get, StatusPath)).Json.GetProperty("revision").GetString()!;
        (code, _, JsonElement interval) = await Send(http, HttpMethod.Put, StatusPath, Preferences(current, true, "Directory", 120, 64));
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(interval.GetProperty("nextAttemptAt").GetDateTimeOffset(), Is.EqualTo(resumed.LastSuccessAt + TimeSpan.FromSeconds(120)),
            "A shorter interval takes effect on the running schedule.");

        // Selecting another destination starts its own schedule; progress against the old one is no longer reported.
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        (code, _, JsonElement switched) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(interval.GetProperty("revision").GetString()!, true, "OneDrive", 120, 64));
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((switched.GetProperty("provider").GetString(), switched.GetProperty("progress").ValueKind),
            Is.EqualTo(("OneDrive", JsonValueKind.Null)));
        Assert.That(Saved(a)!.Directory, Is.EqualTo(_shared), "The API never discards a directory it cannot re-enter.");
        SynchronizationRuntimeSnapshot published = await CycleAsync(app);
        Assert.That((published.State, published.LastSummary!.PublishedBatches), Is.EqualTo((SynchronizationState.Waiting, 1)));

        // Following the connection (no provider) still keeps the path, so the directory can be selected again over HTTP.
        string following = (await Send(http, HttpMethod.Get, StatusPath)).Json.GetProperty("revision").GetString()!;
        (code, _, JsonElement connection) = await Send(http, HttpMethod.Put, StatusPath, Preferences(following, null, null, 120, 64));
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((connection.GetProperty("provider").GetString(), connection.GetProperty("source").GetString()),
            Is.EqualTo(("OneDrive", "OneDriveConnection")));
        Assert.That((Saved(a)!.Provider, Saved(a)!.Directory), Is.EqualTo(((SynchronizationProvider?)null, _shared)));
        (code, _, JsonElement back) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(connection.GetProperty("revision").GetString()!, true, "Directory", 120, 64));
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(back.GetProperty("provider").GetString(), Is.EqualTo("Directory"));
        Assert.That(Saved(a), Is.EqualTo(new SynchronizationSettings
        {
            Enabled = true,
            Provider = SynchronizationProvider.Directory,
            Directory = _shared,
            IntervalSeconds = 120,
            TargetBatchMebibytes = 64
        }));
    }

    [Test]
    public async Task InvalidPreferencesAreRejected()
    {
        ApplicationPaths a = Installation("a");
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        string revision = (await Send(http, HttpMethod.Get, StatusPath)).Json.GetProperty("revision").GetString()!;

        (HttpStatusCode code, _, JsonElement problem) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(revision, true, "Directory", 300, 32));
        Assert.That((code, problem.GetProperty("code").GetString()), Is.EqualTo((HttpStatusCode.Conflict, "directory-not-configured")));
        (code, _, problem) = await Send(http, HttpMethod.Put, StatusPath, Preferences(revision, true, null, 300, 32));
        Assert.That((code, problem.GetProperty("code").GetString()),
            Is.EqualTo((HttpStatusCode.BadRequest, "invalid-synchronization-preferences")));
        (code, _, _) = await Send(http, HttpMethod.Put, StatusPath, Preferences(revision, null, "Elsewhere", 300, 32));
        Assert.That(code, Is.EqualTo(HttpStatusCode.BadRequest));
        (code, _, _) = await Send(http, HttpMethod.Put, StatusPath, Preferences(revision, null, null, 5, 32));
        Assert.That(code, Is.EqualTo(HttpStatusCode.BadRequest));
        (code, _, _) = await Send(http, HttpMethod.Put, StatusPath,
            "{\"revision\":\"" + revision + "\",\"enabled\":null,\"provider\":null,\"intervalSeconds\":300," +
            "\"targetBatchMebibytes\":32,\"directory\":\"/tmp\"}");
        Assert.That(code, Is.EqualTo(HttpStatusCode.BadRequest), "No filesystem path is accepted over HTTP.");
        Assert.That(Saved(a), Is.Null);

        using HttpClient anonymous = new() { BaseAddress = http.BaseAddress };
        using HttpResponseMessage forbidden = await anonymous.PostAsync(StatusPath + "/run",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task InvocationOverridesStayAuthoritativeOverApiPreferences()
    {
        ApplicationPaths a = Installation("a");
        EnableDirectory(a);
        await using WebApplication app = Host(a, synchronization: false);
        await app.StartAsync();
        using HttpClient http = Api(app);
        JsonElement status = (await Send(http, HttpMethod.Get, StatusPath)).Json;
        Assert.That((status.GetProperty("enabled").GetBoolean(), status.GetProperty("source").GetString(),
            status.GetProperty("overrides").GetProperty("enabled").GetBoolean()), Is.EqualTo((false, "Invocation", true)));

        (HttpStatusCode code, _, JsonElement updated) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(status.GetProperty("revision").GetString()!, true, "Directory", 900, 32));
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(updated.GetProperty("preferences").GetProperty("intervalSeconds").GetInt32(), Is.EqualTo(900));
        Assert.That((updated.GetProperty("state").GetString(), updated.GetProperty("enabled").GetBoolean()),
            Is.EqualTo(("Disabled", false)), "The saved preference does not override this invocation.");
        (code, _, JsonElement run) = await Send(http, HttpMethod.Post, StatusPath + "/run", "{}");
        Assert.That((code, run.GetProperty("code").GetString()), Is.EqualTo((HttpStatusCode.Conflict, "synchronization-disabled")));
    }

    [Test]
    public async Task ANullPreferenceFollowsTheConnectionButAnExplicitDisableDoesNot()
    {
        ApplicationPaths a = Installation("a");
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        JsonElement status = (await Send(http, HttpMethod.Get, StatusPath)).Json;
        Assert.That((status.GetProperty("enabled").GetBoolean(), status.GetProperty("source").GetString()),
            Is.EqualTo((true, "OneDriveConnection")));

        (_, _, status) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(status.GetProperty("revision").GetString()!, false, "OneDrive", 300, 32));
        Assert.That((status.GetProperty("enabled").GetBoolean(), status.GetProperty("source").GetString()), Is.EqualTo((false, "Saved")));
        (_, _, status) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(status.GetProperty("revision").GetString()!, null, null, 300, 32));
        Assert.That((status.GetProperty("enabled").GetBoolean(), status.GetProperty("provider").GetString()),
            Is.EqualTo((true, "OneDrive")));
        Assert.That(status.GetProperty("preferences").GetProperty("enabled").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task DisablingDuringACycleSupersedesItWithoutStaleResults()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        GatedHandler gate = new(_graph);
        await using WebApplication app = Host(a, Environment(a, () => new HttpClient(gate, disposeHandler: false)));
        await app.StartAsync();
        using HttpClient http = Api(app);
        SynchronizationRuntimeSnapshot waiting = await Status(app).WaitForAsync(snapshot => snapshot.NextAttemptAt is not null, _timeout.Token);
        _clock.AdvanceTo(waiting.NextAttemptAt!.Value);
        await gate.Entered.Task.WaitAsync(_timeout.Token);

        // Status and local work stay available while the cycle is blocked on the network.
        (HttpStatusCode code, _, JsonElement running) = await Send(http, HttpMethod.Get, StatusPath);
        Assert.That((code, running.GetProperty("state").GetString()), Is.EqualTo((HttpStatusCode.OK, "Running")));
        Assert.That((await app.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1))).InsertedCrafts, Is.EqualTo(1));
        (code, _, JsonElement requested) = await Send(http, HttpMethod.Post, StatusPath + "/run", "{}");
        Assert.That((code, requested.GetProperty("state").GetString()), Is.EqualTo((HttpStatusCode.Accepted, "Running")),
            "A request during a cycle never starts a second one.");

        (code, _, JsonElement disabled) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(running.GetProperty("revision").GetString()!, false, "OneDrive", 300, 32));
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(disabled.GetProperty("enabled").GetBoolean(), Is.False);
        Assert.That(disabled.GetProperty("state").GetString(), Is.AnyOf("Running", "Disabled"),
            "The superseded cycle reports Running only until its cancellation completes.");
        SynchronizationRuntimeSnapshot superseded = await Status(app).WaitForAsync(
            snapshot => snapshot.LastOutcome is not null, _timeout.Token);
        Assert.That(gate.Canceled, Is.True, "The active cycle is cancelled.");
        Assert.That((superseded.State, superseded.LastOutcome, superseded.Problem, superseded.ConsecutiveFailures),
            Is.EqualTo((SynchronizationState.Disabled, (SynchronizationAttemptOutcome?)SynchronizationAttemptOutcome.Superseded,
                SynchronizationProblem.None, 0)));
        Assert.That(superseded.NextAttemptAt, Is.Null);
        Assert.That(Locked(a), Is.False);
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.That(Status(app).Current.State, Is.EqualTo(SynchronizationState.Disabled));

        // Re-enabling resumes from the kept synchronization state.
        gate.Block = false;
        string revision = (await Send(http, HttpMethod.Get, StatusPath)).Json.GetProperty("revision").GetString()!;
        Assert.That((await Send(http, HttpMethod.Put, StatusPath, Preferences(revision, true, "OneDrive", 300, 32))).Code,
            Is.EqualTo(HttpStatusCode.OK));
        SynchronizationRuntimeSnapshot completed = await CycleAsync(app);
        Assert.That((completed.State, completed.LastOutcome, completed.PendingPublications, completed.UnpublishedChanges),
            Is.EqualTo((SynchronizationState.Waiting, (SynchronizationAttemptOutcome?)SynchronizationAttemptOutcome.Completed, 0, (long?)0)));
        Assert.That(_graph.Paths(), Has.Some.EndsWith(".alhistory"), "History interrupted by the superseded cycle is published.");
    }

    [Test]
    public async Task RunNowIsCoalescedAndRespectsSpacing()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        EnableDirectory(a);
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        SynchronizationRuntimeSnapshot first = await CycleAsync(app);

        using HttpResponseMessage accepted = await http.SendAsync(Request(HttpMethod.Post, StatusPath + "/run", "{}"));
        Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That(accepted.Headers.Location?.OriginalString, Is.EqualTo(StatusPath));
        JsonElement body = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync()).RootElement;
        DateTimeOffset spaced = first.LastAttemptAt!.Value + new SynchronizationSchedulePolicy().MinimumSpacing;
        Assert.That(body.GetProperty("nextAttemptAt").GetDateTimeOffset(), Is.EqualTo(spaced),
            "Minimum spacing applies; the trigger delay and the interval do not.");
        Assert.That((await Send(http, HttpMethod.Post, StatusPath + "/run", "{}")).Json.GetProperty("nextAttemptAt").GetDateTimeOffset(),
            Is.EqualTo(spaced));

        SynchronizationRuntimeSnapshot second = await CycleAsync(app);
        Assert.That(second.Attempts, Is.EqualTo(first.Attempts + 1), "Coalesced requests run one cycle.");
        Assert.That(second.NextAttemptAt, Is.EqualTo(_clock.Now + Interval));
    }

    [Test]
    public async Task RunNowCannotBypassAProviderDeadline()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.TooManyRequests, "activityLimitReached", TimeSpan.FromMinutes(20));
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        SynchronizationRuntimeSnapshot throttled = await CycleAsync(app);
        Assert.That(throttled.State, Is.EqualTo(SynchronizationState.Backoff));

        (HttpStatusCode code, _, JsonElement run) = await Send(http, HttpMethod.Post, StatusPath + "/run", "{}");
        Assert.That(code, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That((run.GetProperty("state").GetString(), run.GetProperty("problem").GetString()), Is.EqualTo(("Backoff", "Throttled")));
        Assert.That(run.GetProperty("nextAttemptAt").GetDateTimeOffset(), Is.EqualTo(throttled.LastAttemptAt + TimeSpan.FromMinutes(20)),
            "An explicit request never bypasses the provider's Retry-After.");
    }

    [Test]
    public async Task SigningInThroughTheApiConnectsAndActivatesTheRunningHost()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        JsonElement before = (await Send(http, HttpMethod.Get, StatusPath)).Json;
        Assert.That((before.GetProperty("state").GetString(), before.GetProperty("source").GetString()), Is.EqualTo(("Disabled", "Default")));
        JsonElement disconnected = (await Send(http, HttpMethod.Get, OneDrivePath)).Json;
        Assert.That(disconnected.GetProperty("connection").GetString(), Is.EqualTo("NotConnected"));
        Assert.That(disconnected.GetProperty("signIn").ValueKind, Is.EqualTo(JsonValueKind.Null));

        using HttpResponseMessage started = await http.SendAsync(Request(HttpMethod.Post, SignInPath, "{}"));
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That(started.Headers.Location?.OriginalString, Is.EqualTo(OneDrivePath));
        (string body, JsonElement connection) = await SignInFinished(http);
        Assert.That(connection.GetProperty("signIn").GetProperty("state").GetString(), Is.EqualTo("Succeeded"), body);
        Assert.That((connection.GetProperty("connection").GetString(), connection.GetProperty("accessMode").GetString()),
            Is.EqualTo(("Connected", "AppFolder")), "The default app-folder permission is used.");
        Assert.That(body, Does.Not.Contain(_identity.Username).And.Not.Contain(_identity.UserObjectId)
            .And.Not.Contain(_identity.ClientId).And.Not.Contain("https://"));
        Assert.That(_identity.Consents, Is.EquivalentTo(new[] { $"{_identity.UserObjectId} Files.ReadWrite.AppFolder" }));

        JsonElement activated = (await Send(http, HttpMethod.Get, StatusPath)).Json;
        Assert.That((activated.GetProperty("enabled").GetBoolean(), activated.GetProperty("provider").GetString(),
            activated.GetProperty("source").GetString()), Is.EqualTo((true, "OneDrive", "OneDriveConnection")));
        Assert.That(Saved(a), Is.Null, "The connection supplies the default; no preference is written.");
        SynchronizationRuntimeSnapshot synchronized = await CycleAsync(app);
        Assert.That((synchronized.State, synchronized.LastSummary!.PublishedBatches), Is.EqualTo((SynchronizationState.Waiting, 1)));
    }

    [Test]
    public async Task AFirstConnectionDoesNotOverrideAnExplicitDisable()
    {
        ApplicationPaths a = Installation("a");
        Enable(a, new() { Enabled = false, Provider = SynchronizationProvider.OneDrive });
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        Assert.That((await Send(http, HttpMethod.Post, SignInPath, "{}")).Code, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That((await SignInFinished(http)).Json.GetProperty("connection").GetString(), Is.EqualTo("Connected"));
        JsonElement status = (await Send(http, HttpMethod.Get, StatusPath)).Json;
        Assert.That((status.GetProperty("state").GetString(), status.GetProperty("source").GetString()), Is.EqualTo(("Disabled", "Saved")));
    }

    [Test]
    public async Task SignInIsExclusiveCancellableAndKeepsTheHostResponsive()
    {
        ApplicationPaths a = Installation("a");
        TaskCompletionSource browserOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        OneDriveEnvironment environment = Environment(a, browser: async (_, _, token) =>
        {
            browserOpened.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Unreachable.");
        });
        await using WebApplication app = Host(a, environment);
        await app.StartAsync();
        using HttpClient http = Api(app);

        (HttpStatusCode code, _, JsonElement problem) = await Send(http, HttpMethod.Delete, SignInPath);
        Assert.That((code, problem.GetProperty("code").GetString()), Is.EqualTo((HttpStatusCode.Conflict, "sign-in-not-running")));
        using (SynchronizationStateLock held = SynchronizationService.AcquireStateLock(a.SynchronizationDirectory))
        {
            (code, _, problem) = await Send(http, HttpMethod.Post, SignInPath, "{}");
            Assert.That((code, problem.GetProperty("code").GetString()), Is.EqualTo((HttpStatusCode.Conflict, "synchronization-busy")));
        }

        (code, _, JsonElement started) = await Send(http, HttpMethod.Post, SignInPath, "{}");
        Assert.That((code, started.GetProperty("signIn").GetProperty("state").GetString()), Is.EqualTo((HttpStatusCode.Accepted, "Running")));
        await browserOpened.Task.WaitAsync(_timeout.Token);
        (code, _, problem) = await Send(http, HttpMethod.Post, SignInPath, "{}");
        Assert.That((code, problem.GetProperty("code").GetString()), Is.EqualTo((HttpStatusCode.Conflict, "sign-in-running")));
        (code, _, problem) = await Send(http, HttpMethod.Delete, OneDrivePath);
        Assert.That((code, problem.GetProperty("code").GetString()), Is.EqualTo((HttpStatusCode.Conflict, "sign-in-running")));
        Assert.That(Locked(a), Is.True, "The sign-in holds the cross-process synchronization lock.");
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.Not.EqualTo(ExitCodes.Success));

        // While the user authenticates, status, local imports and queries are unaffected.
        Assert.That((await Send(http, HttpMethod.Get, StatusPath)).Code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await app.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1))).InsertedCrafts, Is.EqualTo(1));
        Assert.That((await http.GetAsync("/api/v1/health")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        (code, _, _) = await Send(http, HttpMethod.Delete, SignInPath);
        Assert.That(code, Is.EqualTo(HttpStatusCode.Accepted));
        JsonElement cancelled = (await SignInFinished(http)).Json;
        Assert.That(cancelled.GetProperty("signIn").GetProperty("state").GetString(), Is.EqualTo("Cancelled"));
        Assert.That(cancelled.GetProperty("connection").GetString(), Is.EqualTo("NotConnected"));
        Assert.That(Locked(a), Is.False);
        Assert.That(Status(app).Current.State, Is.EqualTo(SynchronizationState.Disabled));
    }

    [Test]
    public async Task SignInIsBoundedAndStoppedWithTheHost()
    {
        ApplicationPaths a = Installation("a");
        OneDriveEnvironment environment = Environment(a, browser: async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Unreachable.");
        });
        await using (WebApplication app = Host(a, environment,
            configure: services => services.AddSingleton(new OneDriveSignInOptions { Timeout = TimeSpan.FromMilliseconds(200) })))
        {
            await app.StartAsync();
            using HttpClient http = Api(app);
            Assert.That((await Send(http, HttpMethod.Post, SignInPath, "{}")).Code, Is.EqualTo(HttpStatusCode.Accepted));
            JsonElement signIn = (await SignInFinished(http)).Json.GetProperty("signIn");
            Assert.That((signIn.GetProperty("state").GetString(), signIn.GetProperty("failure").GetProperty("code").GetString()),
                Is.EqualTo(("Failed", "sign-in-timed-out")));
            Assert.That(Locked(a), Is.False);
        }

        await using (WebApplication app = Host(a, environment))
        {
            await app.StartAsync();
            using HttpClient http = Api(app);
            Assert.That((await Send(http, HttpMethod.Post, SignInPath, "{}")).Code, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(Locked(a), Is.True);
            await app.StopAsync(_timeout.Token);
            Assert.That(app.Services.GetRequiredService<OneDriveSignInTracker>().Current!.State, Is.EqualTo(OneDriveSignInState.Cancelled));
        }
        Assert.That(Locked(a), Is.False, "Shutdown releases the lock held by an interrupted sign-in.");
        Assert.That(File.Exists(Path.Combine(a.OneDriveDirectory, "connection.json")), Is.False);
    }

    [Test]
    public async Task SigningInWithAnotherAccountKeepsTheExistingConnection()
    {
        ApplicationPaths a = Installation("a");
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        string connection = Path.Combine(a.OneDriveDirectory, "connection.json");
        byte[] before = await File.ReadAllBytesAsync(connection);
        _identity.UserObjectId = "00000000-0000-0000-aaaa-000000000002";
        _identity.Username = "someone-else@example.test";
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        Assert.That((await Send(http, HttpMethod.Post, SignInPath, "{}")).Code, Is.EqualTo(HttpStatusCode.Accepted));
        (string body, JsonElement result) = await SignInFinished(http);
        Assert.That(result.GetProperty("signIn").GetProperty("failure").GetProperty("code").GetString(), Is.EqualTo("different-account"));
        Assert.That(result.GetProperty("connection").GetString(), Is.EqualTo("Connected"));
        Assert.That(body, Does.Not.Contain(_identity.Username).And.Not.Contain(_identity.UserObjectId));
        Assert.That(await File.ReadAllBytesAsync(connection), Is.EqualTo(before));
    }

    [Test]
    public async Task DisconnectingKeepsHistoryAndProgressAndReleasesThePreference()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "enable", "--interval", "600")).Exit, Is.EqualTo(ExitCodes.Success));
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        await CycleAsync(app);
        string checkpoints = Checkpoints(a);
        IReadOnlyList<string> remote = _graph.Paths();

        (HttpStatusCode code, string body, JsonElement disconnected) = await Send(http, HttpMethod.Delete, OneDrivePath);
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK), body);
        Assert.That(disconnected.GetProperty("connection").GetString(), Is.EqualTo("NotConnected"));
        Assert.That(File.Exists(Path.Combine(a.OneDriveDirectory, "connection.json")), Is.False);
        Assert.That((Saved(a)!.Enabled, Saved(a)!.IntervalSeconds), Is.EqualTo(((bool?)null, 600)));
        Assert.That(Checkpoints(a), Is.EqualTo(checkpoints), "Checkpoints and prepared publications are kept.");
        Assert.That(_graph.Paths(), Is.EqualTo(remote), "Remote history is kept.");
        Assert.That(Crafts(app), Is.EqualTo(new[] { "a-1" }));
        JsonElement status = (await Send(http, HttpMethod.Get, StatusPath)).Json;
        Assert.That(status.GetProperty("enabled").GetBoolean(), Is.False);
        (code, _, JsonElement run) = await Send(http, HttpMethod.Post, StatusPath + "/run", "{}");
        Assert.That((code, run.GetProperty("code").GetString()), Is.EqualTo((HttpStatusCode.Conflict, "synchronization-disabled")));
        Assert.That((await Send(http, HttpMethod.Delete, OneDrivePath)).Code, Is.EqualTo(HttpStatusCode.OK), "Idempotent.");
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "Injects a settings write failure through Unix directory permissions.")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task AFailedSaveLeavesTheRunningConfigurationUnchanged()
    {
        ApplicationPaths a = Installation("a");
        EnableDirectory(a);
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        JsonElement before = (await Send(http, HttpMethod.Get, StatusPath)).Json;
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
            (HttpStatusCode code, _, JsonElement problem) = await Send(http, HttpMethod.Put, StatusPath,
                Preferences(before.GetProperty("revision").GetString()!, false, "Directory", 300, 32));
            Assert.That((code, problem.GetProperty("code").GetString()),
                Is.EqualTo((HttpStatusCode.ServiceUnavailable, "settings-save-failed")));
        }
        finally
        {
            File.SetUnixFileMode(a.DataDirectory, mode);
        }
        SynchronizationRuntimeSnapshot current = Status(app).Current;
        Assert.That((current.State, current.Enabled, current.ConfigurationGeneration),
            Is.EqualTo((SynchronizationState.Waiting, true, before.GetProperty("configurationGeneration").GetInt64())));
        Assert.That(Saved(a)!.Enabled, Is.True);
    }

    private static HttpClient Api(WebApplication app) =>
        new() { BaseAddress = new(app.Services.GetRequiredService<CompanionHttpEndpoint>().ListeningUrl!) };

    private static HttpRequestMessage Request(HttpMethod method, string path, string? body = null)
    {
        HttpRequestMessage request = new(method, path);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (method != HttpMethod.Get)
            request.Headers.Add("X-Artisan-Logbook-Client", "tests");
        return request;
    }

    private async Task<(HttpStatusCode Code, string Body, JsonElement Json)> Send(HttpClient http, HttpMethod method, string path,
        string? body = null)
    {
        using HttpRequestMessage request = Request(method, path, body);
        using HttpResponseMessage response = await http.SendAsync(request, _timeout.Token);
        string text = await response.Content.ReadAsStringAsync(_timeout.Token);
        JsonElement json = text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        return (response.StatusCode, text, json);
    }

    private async Task<(string Body, JsonElement Json)> SignInFinished(HttpClient http)
    {
        while (true)
        {
            (_, string body, JsonElement connection) = await Send(http, HttpMethod.Get, OneDrivePath);
            if (connection.GetProperty("signIn") is { ValueKind: JsonValueKind.Object } signIn
                && signIn.GetProperty("state").GetString() != "Running")
                return (body, connection);
            await Task.Delay(20, _timeout.Token);
        }
    }

    private static string Preferences(string revision, bool? enabled, string? provider, int interval, int target) =>
        JsonSerializer.Serialize(new
        {
            revision,
            enabled,
            provider,
            intervalSeconds = interval,
            targetBatchMebibytes = target
        });
}
