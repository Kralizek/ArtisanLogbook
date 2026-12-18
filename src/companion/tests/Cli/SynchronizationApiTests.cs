using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

using ArtisanLogbook.Cli;
using ArtisanLogbook.ImportService;
using ArtisanLogbook.RemoteStorage;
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
    public async Task UnboundUnmountedDirectoryRequiresManualInitializationAndThenRecovers()
    {
        ApplicationPaths a = Installation("a"), b = Installation("b");
        Seed(a, Craft("a-1"));
        EnableDirectory(a);

        await using (WebApplication app = Host(a))
        {
            await app.StartAsync();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                SynchronizationRuntimeSnapshot blocked = await CycleAsync(app);
                Assert.That((blocked.State, blocked.Problem),
                    Is.EqualTo((SynchronizationState.InterventionRequired, SynchronizationProblem.InitializationRequired)));
                Assert.That(blocked.LastSummary!.PublishedBatches, Is.Zero);
                Assert.That(Directory.EnumerateFileSystemEntries(_shared), Is.Empty,
                    "An existing empty mountpoint is not proof that the intended share is mounted.");
            }
            using HttpClient http = Api(app);
            (HttpStatusCode code, string body, JsonElement status) = await Send(http, HttpMethod.Get, StatusPath);
            Assert.That((code, status.GetProperty("problem").GetString()),
                Is.EqualTo((HttpStatusCode.OK, "InitializationRequired")));
            Assert.That(body, Does.Not.Contain(_shared));
        }

        string underlying = _shared + ".underlying";
        Directory.Move(_shared, underlying);
        Directory.CreateDirectory(_shared);
        (int exit, string output) = await Run(a, "sync", "directory", "run", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(Directory.EnumerateFileSystemEntries(underlying), Is.Empty);

        EnableDirectory(b);
        await using WebApplication hostA = Host(a), hostB = Host(b);
        await hostA.StartAsync();
        await hostB.StartAsync();
        SynchronizationRuntimeSnapshot joined = await CycleAsync(hostB);
        Assert.That(joined.State, Is.EqualTo(SynchronizationState.Waiting));
        Assert.That(Crafts(hostB), Is.EquivalentTo(new[] { "a-1" }), "An unbound installation may join an existing marker.");
        await hostA.Services.GetRequiredService<CompanionRuntimeImports>()
            .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
        Assert.That((await CycleAsync(hostA)).LastSummary!.PublishedChanges, Is.GreaterThan(0));
        Assert.That((await CycleAsync(hostB)).State, Is.EqualTo(SynchronizationState.Waiting));
        Assert.That(Crafts(hostB), Is.EquivalentTo(new[] { "a-1", "1" }));
    }

    [Test]
    public async Task UnboundDirectoryAutomaticallyJoinsMarkerThatAppearsLater()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        EnableDirectory(a);
        await using WebApplication app = Host(a);
        await app.StartAsync();
        Assert.That((await CycleAsync(app)).Problem, Is.EqualTo(SynchronizationProblem.InitializationRequired));
        Assert.That(Directory.EnumerateFileSystemEntries(_shared), Is.Empty);

        await InitializeSharedAsync();
        SynchronizationRuntimeSnapshot recovered = await CycleAsync(app);
        Assert.That(recovered.State, Is.EqualTo(SynchronizationState.Waiting));
        Assert.That(recovered.LastSummary!.PublishedChanges, Is.GreaterThan(0));
    }

    [Test]
    public async Task StatusIsSafeAndKeepsUnknownProgressUnknown()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        await InitializeSharedAsync();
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
            Assert.That(status.GetProperty("directoryConfigured").GetBoolean(), Is.True);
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
    public async Task DesktopFolderSelectionStoresPathButOnlyExposesItsPresence()
    {
        ApplicationPaths a = Installation("a");
        string selectedDirectory = Path.Combine(_directory, "selected-shared-folder");
        Directory.CreateDirectory(selectedDirectory);
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);

        SynchronizationManagement management = app.Services.GetRequiredService<SynchronizationManagement>();
        Assert.That(management.RequiresSharedDirectoryReplacementConfirmation(selectedDirectory), Is.False);
        Assert.That(management.ConfigureSharedDirectory(selectedDirectory, confirmedActiveReplacement: false, _timeout.Token),
            Is.False);

        (HttpStatusCode code, string body, JsonElement status) = await Send(http, HttpMethod.Get, StatusPath);
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(status.GetProperty("directoryConfigured").GetBoolean(), Is.True);
        Assert.That(body, Does.Not.Contain(selectedDirectory).And.Not.Contain("\"directory\""));
        Assert.That(Saved(a)?.Directory, Is.EqualTo(selectedDirectory));
        Assert.That(status.GetProperty("state").GetString(), Is.EqualTo("Disabled"),
            "Choosing a folder does not implicitly enable or switch synchronization.");
    }

    [Test]
    public async Task DisabledDirectoryReplacementNeedsNoConfirmationAndStaysDisabled()
    {
        ApplicationPaths a = Installation("a");
        string previousDirectory = Path.Combine(_directory, "previous-folder");
        string selectedDirectory = Path.Combine(_directory, "selected-folder");
        Directory.CreateDirectory(previousDirectory);
        Directory.CreateDirectory(selectedDirectory);
        Enable(a, new()
        {
            Enabled = false,
            Provider = SynchronizationProvider.Directory,
            Directory = previousDirectory
        });
        await using WebApplication app = Host(a);
        await app.StartAsync();

        SynchronizationManagement management = app.Services.GetRequiredService<SynchronizationManagement>();
        Assert.That(management.RequiresSharedDirectoryReplacementConfirmation(selectedDirectory), Is.False);
        Assert.That(management.ConfigureSharedDirectory(selectedDirectory, confirmedActiveReplacement: false, _timeout.Token),
            Is.False);
        Assert.That(Saved(a), Is.EqualTo(new SynchronizationSettings
        {
            Enabled = false,
            Provider = SynchronizationProvider.Directory,
            Directory = selectedDirectory
        }));
        Assert.That(Status(app).Current.State, Is.EqualTo(SynchronizationState.Disabled));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SelectingFolderDoesNotApplyPendingCliEnableWhileDisabled(bool overridden)
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        string pendingDirectory = Path.Combine(_directory, "pending-folder");
        string selectedDirectory = Path.Combine(_directory, "selected-folder");
        Directory.CreateDirectory(pendingDirectory);
        Directory.CreateDirectory(selectedDirectory);
        ApplicationPaths initializer = Installation("folder-initializer");
        (int exit, string output) = await Run(initializer, "sync", "directory", "run", selectedDirectory);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);

        await using (WebApplication app = Host(a, synchronization: overridden ? false : null))
        {
            await app.StartAsync();
            Assert.That(Status(app).Current.State, Is.EqualTo(SynchronizationState.Disabled));
            (exit, output) = await Run(a, "sync", "directory", "enable", pendingDirectory,
                "--interval", "900", "--target-batch-mib", "64");
            Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
            SynchronizationManagement management = app.Services.GetRequiredService<SynchronizationManagement>();
            Assert.That(management.RequiresSharedDirectoryReplacementConfirmation(selectedDirectory), Is.False);
            Assert.That(management.ConfigureSharedDirectory(selectedDirectory, confirmedActiveReplacement: false, _timeout.Token),
                Is.False);
            Assert.That(Saved(a), Is.EqualTo(new SynchronizationSettings
            {
                Enabled = true,
                Provider = SynchronizationProvider.Directory,
                Directory = selectedDirectory,
                IntervalSeconds = 900,
                TargetBatchMebibytes = 64
            }));
            Assert.That((Status(app).Current.State, Status(app).Current.Enabled, Status(app).Current.Provider,
                Status(app).Current.Interval),
                Is.EqualTo((SynchronizationState.Disabled, false, (SynchronizationProvider?)null, Interval)));
            Assert.That(management.SubmitRun, Throws.TypeOf<SynchronizationRequestException>());
            Assert.That(Directory.EnumerateFiles(selectedDirectory, "*.alhistory", SearchOption.AllDirectories), Is.Empty);
        }

        await using WebApplication restarted = Host(a);
        await restarted.StartAsync();
        Assert.That((Status(restarted).Current.Enabled, Status(restarted).Current.Provider, Status(restarted).Current.Interval),
            Is.EqualTo((true, (SynchronizationProvider?)SynchronizationProvider.Directory, TimeSpan.FromSeconds(900))));
        Assert.That((await CycleAsync(restarted)).LastSummary!.PublishedBatches, Is.EqualTo(1));
    }

    [Test]
    public async Task ReplacingActiveDirectoryRequiresConfirmationAndPreservesPreviousCheckpoints()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        (int initializationExit, string initializationOutput) = await Run(a, "sync", "directory", "run", _shared);
        Assert.That(initializationExit, Is.EqualTo(ExitCodes.Success), initializationOutput);
        Assert.That(initializationOutput,
            Does.Contain("Synchronization completed.").And.Contain("Published: 1 batches"));
        EnableDirectory(a);
        string selectedDirectory = Path.Combine(_directory, "selected-folder");
        Directory.CreateDirectory(selectedDirectory);

        await using WebApplication app = Host(a);
        await app.StartAsync();
        SynchronizationRuntimeSnapshot cycle = await CycleAsync(app);
        Assert.That(cycle.LastSummary!.PublishedBatches, Is.Zero,
            "The manual initialization already published the first batch before automatic synchronization was enabled.");
        string checkpoints = Checkpoints(a);
        SynchronizationManagement management = app.Services.GetRequiredService<SynchronizationManagement>();
        SynchronizationRuntimeSnapshot active = Status(app).Current;

        Assert.That(management.RequiresSharedDirectoryReplacementConfirmation(selectedDirectory), Is.True);
        SynchronizationRequestException rejection = Assert.Throws<SynchronizationRequestException>(
            () => management.ConfigureSharedDirectory(selectedDirectory, confirmedActiveReplacement: false, _timeout.Token))!;
        Assert.That(rejection.Code, Is.EqualTo("active-directory-replacement-confirmation-required"));
        Assert.That(Saved(a)?.Directory, Is.EqualTo(_shared), "A rejected replacement does not persist the new path.");
        Assert.That(Status(app).Current.ConfigurationGeneration, Is.EqualTo(active.ConfigurationGeneration));
        Assert.That(Directory.EnumerateFileSystemEntries(selectedDirectory), Is.Empty,
            "The unconfirmed destination receives no synchronization writes.");

        Assert.That(management.ConfigureSharedDirectory(selectedDirectory, confirmedActiveReplacement: true, _timeout.Token),
            Is.True);
        Assert.That(Saved(a)?.Directory, Is.EqualTo(selectedDirectory));
        Assert.That(Status(app).Current.Provider, Is.EqualTo(SynchronizationProvider.Directory));
        Assert.That(Status(app).Current.Enabled, Is.True);
        Assert.That(Checkpoints(a), Is.EqualTo(checkpoints));
        Assert.That(Directory.EnumerateFileSystemEntries(selectedDirectory), Is.Empty,
            "Confirmation changes the active destination but does not publish by itself.");

        using HttpClient http = Api(app);
        (HttpStatusCode code, string body, _) = await Send(http, HttpMethod.Get, StatusPath);
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(body, Does.Not.Contain(_shared).And.Not.Contain(selectedDirectory).And.Not.Contain("\"directory\""));
    }

    [Test]
    public async Task ReplacingActiveDirectoryDuringPublicationRequiresConfirmation()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        await InitializeSharedAsync();
        EnableDirectory(a);
        string selectedDirectory = Path.Combine(_directory, "selected-folder");
        Directory.CreateDirectory(selectedDirectory);
        GatedDirectoryPublication gate = new();
        await using (WebApplication app = Host(a, configure: services =>
            services.AddSingleton<DirectoryStorageFactory>(_ => directory => new GatedDirectoryStorage(directory, gate))))
        {
            await app.StartAsync();
            try
            {
                SynchronizationRuntimeSnapshot waiting = await Status(app).WaitForAsync(
                    snapshot => snapshot.NextAttemptAt is not null, _timeout.Token);
                _clock.AdvanceTo(waiting.NextAttemptAt!.Value);
                await gate.Entered.Task.WaitAsync(_timeout.Token);
                Assert.That(Directory.EnumerateFiles(_shared, ".tmp-*", SearchOption.AllDirectories), Is.Not.Empty,
                    "The old destination has an open temporary publication.");
                SynchronizationManagement management = app.Services.GetRequiredService<SynchronizationManagement>();
                long generation = Status(app).Current.ConfigurationGeneration;
                Assert.That(management.RequiresSharedDirectoryReplacementConfirmation(selectedDirectory), Is.True);
                Assert.Throws<SynchronizationRequestException>(() =>
                    management.ConfigureSharedDirectory(selectedDirectory, confirmedActiveReplacement: false, _timeout.Token));
                Assert.That(Saved(a)?.Directory, Is.EqualTo(_shared));
                Assert.That(Status(app).Current.ConfigurationGeneration, Is.EqualTo(generation));
                Assert.That(gate.Canceled.Task.IsCompleted, Is.False);
                Assert.That(Directory.EnumerateFileSystemEntries(selectedDirectory), Is.Empty);

                Assert.That(management.ConfigureSharedDirectory(selectedDirectory, confirmedActiveReplacement: true, _timeout.Token),
                    Is.True);
                await gate.Canceled.Task.WaitAsync(_timeout.Token);
                Assert.That(Saved(a)?.Directory, Is.EqualTo(selectedDirectory));
                Assert.That(Directory.EnumerateFileSystemEntries(selectedDirectory), Is.Empty);
            }
            finally
            {
                gate.Release.TrySetResult();
                await app.StopAsync();
            }
        }
        Assert.That(Locked(a), Is.False);
        Assert.That(Directory.EnumerateFiles(_shared, "*.alhistory", SearchOption.AllDirectories), Is.Empty,
            "The cancelled publication was not made visible at the old destination.");
        (int exit, string output) = await Run(a, "sync", "directory", "run", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Published: 1 batches"), "The old destination's prepared publication survives.");
        (exit, output) = await Run(a, "sync", "directory", "run", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Published: 0 batches"), "Retry does not duplicate the publication.");
    }

    [Test]
    public async Task SelectingFolderDuringOneDrivePublicationDoesNotRedirectOrCancelIt()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit,
            Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "enable")).Exit, Is.EqualTo(ExitCodes.Success));
        GatedHandler gate = new(_graph);
        string pendingDirectory = Path.Combine(_directory, "pending-folder");
        string selectedDirectory = Path.Combine(_directory, "selected-folder");
        Directory.CreateDirectory(pendingDirectory);
        Directory.CreateDirectory(selectedDirectory);
        ApplicationPaths initializer = Installation("folder-initializer");
        (int initializationExit, string initializationOutput) =
            await Run(initializer, "sync", "directory", "run", selectedDirectory);
        Assert.That(initializationExit, Is.EqualTo(ExitCodes.Success), initializationOutput);

        await using WebApplication app = Host(a, Environment(a, () => new HttpClient(gate, disposeHandler: false)));
        await app.StartAsync();
        try
        {
            gate.Block = false;
            Assert.That((await CycleAsync(app)).LastSummary!.PublishedBatches, Is.EqualTo(1));
            await app.Services.GetRequiredService<CompanionRuntimeImports>()
                .ImportSavedVariablesAsync(CompanionCommandAppTests.Snapshot(1, null, 1));
            gate.Block = true;
            SynchronizationRuntimeSnapshot waiting = await Status(app).WaitForAsync(
                snapshot => snapshot.NextAttemptAt < _clock.Now + Interval, _timeout.Token);
            _clock.AdvanceTo(waiting.NextAttemptAt!.Value);
            await gate.Entered.Task.WaitAsync(_timeout.Token);
            (int exit, string output) = await Run(a, "sync", "directory", "enable", pendingDirectory,
                "--interval", "900", "--target-batch-mib", "64");
            Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);

            SynchronizationManagement management = app.Services.GetRequiredService<SynchronizationManagement>();
            Assert.That(Status(app).Current.State, Is.EqualTo(SynchronizationState.Running));
            Assert.That(management.RequiresSharedDirectoryReplacementConfirmation(selectedDirectory), Is.False);
            Assert.That(management.ConfigureSharedDirectory(selectedDirectory, confirmedActiveReplacement: false, _timeout.Token),
                Is.False);
            Assert.That((Status(app).Current.State, Status(app).Current.Provider), Is.EqualTo(
                (SynchronizationState.Running, SynchronizationProvider.OneDrive)));
            Assert.That(gate.Canceled, Is.False, "Changing an inactive folder preference does not supersede OneDrive publication.");
            Assert.That(Saved(a), Is.EqualTo(new SynchronizationSettings
            {
                Enabled = true,
                Provider = SynchronizationProvider.Directory,
                Directory = selectedDirectory,
                IntervalSeconds = 900,
                TargetBatchMebibytes = 64
            }));
            Assert.That(Status(app).Current.Interval, Is.EqualTo(Interval), "Unrelated CLI preferences stay pending.");
            Assert.That(Directory.EnumerateFiles(selectedDirectory, "*.alhistory", SearchOption.AllDirectories), Is.Empty);

            using HttpClient http = Api(app);
            (HttpStatusCode code, string body, _) = await Send(http, HttpMethod.Get, StatusPath);
            Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(body, Does.Not.Contain(selectedDirectory).And.Not.Contain("\"directory\""));
        }
        finally
        {
            await app.StopAsync();
        }
        Assert.That(gate.Canceled, Is.True);
        Assert.That(Locked(a), Is.False);
    }

    [Test]
    public async Task PreferencesApplyWithoutRestartAndKeepOtherSettings()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        await InitializeSharedAsync();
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
        await using (WebApplication fresh = Host(a))
        {
            await fresh.StartAsync();
            using HttpClient http = Api(fresh);
            JsonElement initialStatus = (await Send(http, HttpMethod.Get, StatusPath)).Json;
            Assert.That((initialStatus.GetProperty("enabled").GetBoolean(), initialStatus.GetProperty("source").GetString(),
                initialStatus.GetProperty("preferences").ValueKind), Is.EqualTo((false, "Default", JsonValueKind.Null)));
            (_, _, JsonElement disabledStatus) = await Send(http, HttpMethod.Put, StatusPath,
                Preferences(initialStatus.GetProperty("revision").GetString()!, false, null, 300, 32));
            Assert.That((disabledStatus.GetProperty("enabled").GetBoolean(), disabledStatus.GetProperty("source").GetString(),
                disabledStatus.GetProperty("preferences").GetProperty("enabled").GetBoolean()),
                Is.EqualTo((false, "Saved", false)));
        }

        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit,
            Is.EqualTo(ExitCodes.Success));
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient connected = Api(app);
        JsonElement status = (await Send(connected, HttpMethod.Get, StatusPath)).Json;
        Assert.That((status.GetProperty("enabled").GetBoolean(), status.GetProperty("provider").GetString(),
            status.GetProperty("source").GetString()), Is.EqualTo((false, "OneDrive", "Saved")),
            "An explicit off selected before the first connection stays off.");

        (_, _, status) = await Send(connected, HttpMethod.Put, StatusPath,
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
        await InitializeSharedAsync();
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

    [Test]
    public async Task ProviderDeadlinesFollowTheirDestinationAcrossSwitchesAndDisabling()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        await InitializeSharedAsync();
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Enable(a, new() { Enabled = true, Provider = SynchronizationProvider.OneDrive, Directory = _shared });
        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.TooManyRequests, "activityLimitReached", TimeSpan.FromMinutes(20));
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        SynchronizationRuntimeSnapshot throttled = await CycleAsync(app);
        Assert.That(throttled.State, Is.EqualTo(SynchronizationState.Backoff));
        DateTimeOffset deadline = throttled.LastAttemptAt!.Value + TimeSpan.FromMinutes(20);
        _graph.Intercept = null;

        // Another destination is not governed by OneDrive's deadline, and synchronizes meanwhile.
        JsonElement directory = await Put(http, true, "Directory");
        Assert.That(directory.GetProperty("nextAttemptAt").GetDateTimeOffset(), Is.LessThan(deadline));
        Assert.That((await CycleAsync(app)).State, Is.EqualTo(SynchronizationState.Waiting));

        // Disabling and re-enabling OneDrive, or switching back to it, cannot bypass its deadline.
        Assert.That((await Put(http, false, "OneDrive")).GetProperty("state").GetString(), Is.EqualTo("Disabled"));
        JsonElement back = await Put(http, true, "OneDrive");
        Assert.That((back.GetProperty("state").GetString(), back.GetProperty("nextAttemptAt").GetDateTimeOffset()),
            Is.EqualTo(("Waiting", deadline)));
        (HttpStatusCode code, _, JsonElement run) = await Send(http, HttpMethod.Post, StatusPath + "/run", "{}");
        Assert.That((code, run.GetProperty("nextAttemptAt").GetDateTimeOffset()), Is.EqualTo((HttpStatusCode.Accepted, deadline)));
        SynchronizationRuntimeSnapshot resumed = await CycleAsync(app);
        Assert.That((resumed.State, resumed.LastAttemptAt), Is.EqualTo((SynchronizationState.Waiting, (DateTimeOffset?)deadline)));
    }

    [Test]
    public async Task AReconfigurationBeforeAdmissionCannotStartACycleBeforeAProviderDeadline()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Enable(a, new() { Enabled = true, Provider = SynchronizationProvider.OneDrive, Directory = _shared });
        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.TooManyRequests, "activityLimitReached", TimeSpan.FromMinutes(20));
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        SynchronizationRuntimeSnapshot throttled = await CycleAsync(app);
        DateTimeOffset deadline = throttled.LastAttemptAt!.Value + TimeSpan.FromMinutes(20);
        _graph.Intercept = null;

        int registrations = _clock.Registrations;
        DateTimeOffset due = (await Put(http, true, "Directory")).GetProperty("nextAttemptAt").GetDateTimeOffset();
        await _clock.WaitForRegistrationAsync(registrations, _timeout.Token);
        SynchronizationRuntimeSnapshot before = Status(app).Current;

        // The scheduler reads the directory's due time, then OneDrive becomes current before it admits the cycle.
        SynchronizationWorker worker = app.Services.GetRequiredService<SynchronizationWorker>();
        SynchronizationSettings oneDrive = Saved(a)! with { Provider = SynchronizationProvider.OneDrive };
        _clock.OnNextRead(() => worker.Apply(oneDrive));
        registrations = _clock.Registrations;
        _clock.AdvanceTo(due);
        await _clock.WaitForRegistrationAsync(registrations, _timeout.Token);

        SynchronizationRuntimeSnapshot after = Status(app).Current;
        Assert.That((after.Provider, after.Attempts, after.LastAttemptAt, after.NextAttemptAt),
            Is.EqualTo(((SynchronizationProvider?)SynchronizationProvider.OneDrive, before.Attempts, before.LastAttemptAt,
                (DateTimeOffset?)deadline)), "Eligibility is rechecked when the cycle is admitted.");
    }

    [Test]
    public async Task ASupersededAttemptKeepsTheProviderDeadlineItReceived()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Enable(a, new() { Enabled = true, Provider = SynchronizationProvider.OneDrive, Directory = _shared });
        ThrottlingHandler throttling = new(_graph, TimeSpan.FromMinutes(20));
        await using WebApplication app = Host(a, Environment(a, () => new HttpClient(throttling, disposeHandler: false)));
        await app.StartAsync();
        using HttpClient http = Api(app);
        SynchronizationRuntimeSnapshot waiting = await Status(app).WaitForAsync(snapshot => snapshot.NextAttemptAt is not null, _timeout.Token);
        _clock.AdvanceTo(waiting.NextAttemptAt!.Value);
        await throttling.Entered.Task.WaitAsync(_timeout.Token);

        // Away and back while the request is in flight: the cycle is superseded, but OneDrive is current again.
        await Put(http, true, "Directory");
        await Put(http, true, "OneDrive");
        DateTimeOffset received = _clock.Now;
        throttling.Release.TrySetResult();
        SynchronizationRuntimeSnapshot superseded = await Status(app).WaitForAsync(
            snapshot => snapshot.LastOutcome is not null && snapshot.State != SynchronizationState.Running, _timeout.Token);
        Assert.That((superseded.LastOutcome, superseded.ConsecutiveFailures, superseded.NextAttemptAt),
            Is.EqualTo(((SynchronizationAttemptOutcome?)SynchronizationAttemptOutcome.Superseded, 0,
                (DateTimeOffset?)(received + TimeSpan.FromMinutes(20)))));
        (_, _, JsonElement run) = await Send(http, HttpMethod.Post, StatusPath + "/run", "{}");
        Assert.That(run.GetProperty("nextAttemptAt").GetDateTimeOffset(), Is.EqualTo(received + TimeSpan.FromMinutes(20)));
    }

    [Test]
    public async Task ReauthenticationKeepsTheDestinationButAnotherAccountStartsFresh()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", _identity.ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        CapturingLoggerProvider logs = new();
        await using WebApplication app = Host(a, logs: logs);
        await app.StartAsync();
        using HttpClient http = Api(app);
        Assert.That((await CycleAsync(app)).Progress, Is.Not.Null);
        _graph.Intercept = _ => FakeGraph.Error(HttpStatusCode.TooManyRequests, "activityLimitReached", TimeSpan.FromMinutes(20));
        Assert.That((await Send(http, HttpMethod.Post, StatusPath + "/run", "{}")).Code, Is.EqualTo(HttpStatusCode.Accepted));
        SynchronizationRuntimeSnapshot throttled = await CycleAsync(app);
        Assert.That(throttled.State, Is.EqualTo(SynchronizationState.Backoff));
        DateTimeOffset deadline = throttled.LastAttemptAt!.Value + TimeSpan.FromMinutes(20);
        _graph.Intercept = null;

        // Signing in again to the same account, drive and app folder keeps the destination and its deadline.
        Assert.That((await Send(http, HttpMethod.Post, SignInPath, "{}")).Code, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That((await SignInFinished(http)).Json.GetProperty("signIn").GetProperty("state").GetString(), Is.EqualTo("Succeeded"));
        JsonElement same = (await Send(http, HttpMethod.Get, StatusPath)).Json;
        Assert.That((same.GetProperty("state").GetString(), same.GetProperty("consecutiveFailures").GetInt32(),
            same.GetProperty("nextAttemptAt").GetDateTimeOffset(), same.GetProperty("progress").ValueKind),
            Is.EqualTo(("Backoff", 1, deadline, JsonValueKind.Object)));

        // A deliberately connected different account is a new destination: nothing of the old one governs it.
        Assert.That((await Send(http, HttpMethod.Delete, OneDrivePath)).Code, Is.EqualTo(HttpStatusCode.OK));
        _identity.UserObjectId = "00000000-0000-0000-aaaa-000000000002";
        _identity.Username = "someone-else@example.test";
        Assert.That((await Send(http, HttpMethod.Post, SignInPath, "{}")).Code, Is.EqualTo(HttpStatusCode.Accepted));
        Assert.That((await SignInFinished(http)).Json.GetProperty("signIn").GetProperty("state").GetString(), Is.EqualTo("Succeeded"));
        (_, string body, JsonElement other) = await Send(http, HttpMethod.Get, StatusPath);
        Assert.That((other.GetProperty("state").GetString(), other.GetProperty("problem").ValueKind,
            other.GetProperty("consecutiveFailures").GetInt32(), other.GetProperty("progress").ValueKind),
            Is.EqualTo(("Waiting", JsonValueKind.Null, 0, JsonValueKind.Null)));
        Assert.That(other.GetProperty("nextAttemptAt").GetDateTimeOffset(), Is.LessThan(deadline));
        SynchronizationRuntimeSnapshot fresh = await CycleAsync(app);
        Assert.That((fresh.State, fresh.LastAttemptAt < deadline), Is.EqualTo((SynchronizationState.Waiting, true)));
        Assert.That(fresh.Progress, Is.Not.Null, "Progress is reported again once the new destination was synchronized.");
        Assert.Multiple(() =>
        {
            foreach (string secret in new[] { _identity.UserObjectId, "00000000-0000-0000-aaaa-000000000001", _identity.Username })
            {
                Assert.That(body, Does.Not.Contain(secret));
                Assert.That(logs.Entries.Select(entry => entry.Message), Has.None.Contains(secret));
            }
        });
    }

    [Test]
    public async Task ExternalPreferenceChangesAreReportedWithTheirRevisionAndProtectedFromStaleUpdates()
    {
        ApplicationPaths a = Installation("a");
        EnableDirectory(a);
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        JsonElement before = (await Send(http, HttpMethod.Get, StatusPath)).Json;
        string stale = before.GetProperty("revision").GetString()!;

        Assert.That((await Run(a, "sync", "disable")).Exit, Is.EqualTo(ExitCodes.Success));
        JsonElement external = (await Send(http, HttpMethod.Get, StatusPath)).Json;
        Assert.That(external.GetProperty("revision").GetString(), Is.Not.EqualTo(stale));
        Assert.That(external.GetProperty("preferences").GetProperty("enabled").GetBoolean(), Is.False,
            "The persisted preferences come from the same snapshot as the revision.");
        Assert.That((external.GetProperty("enabled").GetBoolean(), external.GetProperty("state").GetString(),
            external.GetProperty("configurationGeneration").GetInt64()),
            Is.EqualTo((true, "Waiting", before.GetProperty("configurationGeneration").GetInt64())),
            "CLI changes are not hot-reloaded into the running host.");

        (HttpStatusCode code, _, JsonElement conflict) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(stale, true, "Directory", 900, 32));
        Assert.That((code, conflict.GetProperty("code").GetString()), Is.EqualTo((HttpStatusCode.Conflict, "settings-conflict")));
        Assert.That(Saved(a)!.Enabled, Is.False, "The external change is never overwritten by a stale client.");

        (code, _, JsonElement applied) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(external.GetProperty("revision").GetString()!, false, "Directory", 900, 32));
        Assert.That((code, applied.GetProperty("state").GetString(), applied.GetProperty("preferences").GetProperty("intervalSeconds").GetInt32()),
            Is.EqualTo((HttpStatusCode.OK, "Disabled", 900)));
        Assert.That(new CompanionSettingsStore(a).Load().Settings!.Monitoring.Enabled, Is.False, "Other settings are kept.");
    }

    private sealed class GatedDirectoryPublication
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GatedDirectoryStorage(string directory, GatedDirectoryPublication gate) : ISyncStorage
    {
        private readonly LocalDirectoryStorage _inner = new(directory);

        public Task<IReadOnlyList<StorageEntry>> ListAsync(StorageKey? folder, CancellationToken cancellationToken) =>
            _inner.ListAsync(folder, cancellationToken);

        public Task<Stream?> OpenReadAsync(StorageKey key, CancellationToken cancellationToken) =>
            _inner.OpenReadAsync(key, cancellationToken);

        public Task<PublishOutcome> PublishIfAbsentAsync(StorageKey key, Stream content, CancellationToken cancellationToken) =>
            _inner.PublishIfAbsentAsync(key,
                key.Name.EndsWith(".alhistory", StringComparison.Ordinal) ? new GatedPublicationStream(content, gate) : content,
                cancellationToken);
    }

    private sealed class GatedPublicationStream(Stream inner, GatedDirectoryPublication gate) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            gate.Entered.TrySetResult();
            try
            {
                await gate.Release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                gate.Canceled.TrySetResult();
                throw;
            }
            return await inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Test]
    public async Task ConcurrentReadsAlwaysPairPreferencesWithTheirRevision()
    {
        ApplicationPaths a = Installation("a");
        EnableDirectory(a);
        await using WebApplication app = Host(a);
        await app.StartAsync();
        using HttpClient http = Api(app);
        ConcurrentBag<(string Revision, int Interval)> observed = [];
        using CancellationTokenSource done = new();

        async Task ReadAsync()
        {
            while (!done.IsCancellationRequested)
            {
                JsonElement status = (await Send(http, HttpMethod.Get, StatusPath)).Json;
                observed.Add((status.GetProperty("revision").GetString()!,
                    status.GetProperty("preferences").GetProperty("intervalSeconds").GetInt32()));
            }
        }

        Task[] readers = [.. Enumerable.Range(0, 4).Select(_ => Task.Run(ReadAsync))];
        Dictionary<string, int> written = [];
        string revision = (await Send(http, HttpMethod.Get, StatusPath)).Json.GetProperty("revision").GetString()!;
        written[revision] = SynchronizationSettings.DefaultIntervalSeconds;
        for (int i = 0; i < 20; i++)
        {
            int interval = 60 + i;
            (HttpStatusCode code, _, JsonElement updated) = await Send(http, HttpMethod.Put, StatusPath,
                Preferences(revision, true, "Directory", interval, 32));
            Assert.That(code, Is.EqualTo(HttpStatusCode.OK));
            revision = updated.GetProperty("revision").GetString()!;
            written[revision] = interval;
        }
        await done.CancelAsync();
        await Task.WhenAll(readers);

        Assert.That(observed, Is.Not.Empty);
        Assert.That(observed.Where(pair => !written.TryGetValue(pair.Revision, out int interval) || interval != pair.Interval),
            Is.Empty, "Every response pairs a revision with the preferences it identifies.");
        Assert.That(Status(app).Current.Interval, Is.EqualTo(TimeSpan.FromSeconds(79)));
    }

    private async Task<JsonElement> Put(HttpClient http, bool? enabled, string? provider)
    {
        string revision = (await Send(http, HttpMethod.Get, StatusPath)).Json.GetProperty("revision").GetString()!;
        (HttpStatusCode code, string body, JsonElement status) = await Send(http, HttpMethod.Put, StatusPath,
            Preferences(revision, enabled, provider, SynchronizationSettings.DefaultIntervalSeconds,
                SynchronizationSettings.DefaultTargetBatchMebibytes));
        Assert.That(code, Is.EqualTo(HttpStatusCode.OK), body);
        return status;
    }

    /// <summary>Holds the first upload, ignoring cancellation, then answers it with a provider deadline.</summary>
    private sealed class ThrottlingHandler(HttpMessageHandler inner, TimeSpan retryAfter) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner = new(inner, disposeHandler: false);
        private int _held;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put && Interlocked.Exchange(ref _held, 1) == 0)
            {
                Entered.TrySetResult();
                await Release.Task;
                return FakeGraph.Error(HttpStatusCode.TooManyRequests, "activityLimitReached", retryAfter);
            }
            return await _inner.SendAsync(request, cancellationToken);
        }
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
