using ArtisanLogbook.Cli;
using ArtisanLogbook.Cli.Commands;
using ArtisanLogbook.History;
using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Runtime;

using NUnit.Framework;

using Spectre.Console.Testing;

using Tests.OneDrive;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace Tests.Cli;

[TestFixture]
public sealed class OneDriveCommandTests
{
    private static readonly GameContext Retail = new(GameProject.Retail);
    private string _directory = null!;
    private FakeGraph _graph = null!;
    private FakeIdentity _identity = null!;
    private readonly Dictionary<string, MemoryTokenCache> _caches = [];

    private string ClientId => _identity.ClientId;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ArtisanLogbook.OneDrive.Cli.Tests", Guid.NewGuid().ToString("N"));
        _identity = new FakeIdentity();
        _graph = new FakeGraph();
        _graph.AcceptToken = _identity.IssuedTokens.Contains;
        _caches.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        Assert.That(_graph.Violations, Is.Empty);
        _graph.Dispose();
        _identity.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public async Task TwoInstallationsSignInOnceAndSynchronizeThroughOneDrive()
    {
        ApplicationPaths a = Installation("a"), b = Installation("b");
        Seed(a, Craft("a-1"), Craft("a-2"));
        Seed(b, Craft("b-1"));

        (int exit, string output) = await Run(a, "sync", "onedrive", "login", "--client-id", ClientId);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Signed in as player@example.test").And.Contain("Automatic synchronization: on (OneDrive, every 300 seconds)")
            .And.Contain("nothing was synchronized now"));
        Assert.That(output, Does.Contain("enter the code"), "The device-code instructions are shown to the user.");
        Assert.That(File.Exists(Path.Combine(a.OneDriveDirectory, "connection.json")), Is.True);
        Assert.That(_graph.Paths(), Is.Empty, "Signing in does not start synchronization.");
        Assert.That((await Run(b, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        int signIns = _identity.DeviceCodeRequests;

        (exit, output) = await Run(a, "sync", "onedrive", "run");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Published: 1 batches"));
        (exit, output) = await Run(b, "sync", "onedrive", "run");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("crafts inserted 2"));
        Assert.That((await Run(a, "sync", "onedrive", "run")).Output, Does.Contain("crafts inserted 1"));
        Assert.That(Crafts(a), Is.EquivalentTo(new[] { "a-1", "a-2", "b-1" }));
        Assert.That(Crafts(b), Is.EquivalentTo(new[] { "a-1", "a-2", "b-1" }));
        Assert.That(_identity.DeviceCodeRequests, Is.EqualTo(signIns), "Later runs authenticate silently.");

        (exit, output) = await Run(a, "sync", "onedrive", "status");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Connection check succeeded").And.Contain("Location: onedrive:v1;"));
        (exit, output) = await Run(a, "sync", "status");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("onedrive:v1;"));

        // The directory provider remains available and independent.
        string shared = Path.Combine(_directory, "shared");
        Directory.CreateDirectory(shared);
        Assert.That((await Run(a, "sync", "directory", "run", shared)).Exit, Is.EqualTo(ExitCodes.Success));
    }

    [Test]
    public async Task LogoutRemovesCredentialsButKeepsRemoteHistory()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "run")).Exit, Is.EqualTo(ExitCodes.Success));
        int objects = _graph.Paths().Count;

        (int exit, string output) = await Run(a, "sync", "onedrive", "logout");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("removed 1 cached account").And.Contain("were kept"));
        Assert.That(_graph.Paths(), Has.Count.EqualTo(objects));
        Assert.That(File.Exists(Path.Combine(a.OneDriveDirectory, "connection.json")), Is.False);

        (exit, output) = await Run(a, "sync", "onedrive", "run");
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(output, Does.Contain("not connected to OneDrive"));
        Assert.That((await Run(a, "sync", "onedrive", "status")).Output, Does.Contain("not connected"));
    }

    [Test]
    public async Task ChangingAccountsOrApplicationsIsNeverSilent()
    {
        ApplicationPaths a = Installation("a");
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        string connection = File.ReadAllText(Path.Combine(a.OneDriveDirectory, "connection.json"));

        (int exit, string output) = await Run(a, "sync", "onedrive", "login", "--client-id", "99999999-2222-3333-4444-555555555555");
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(output, Does.Contain("different application"));

        // Every login option together still routes to login, and the application check precedes any sign-in.
        int signIns = _identity.DeviceCodeRequests;
        (exit, output) = await Run(a, "sync", "onedrive", "login", "--browser", "--full-drive", "--client-id",
            "99999999-2222-3333-4444-555555555555");
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(output, Does.Contain("different application"));
        Assert.That(_identity.DeviceCodeRequests, Is.EqualTo(signIns));

        _identity.UserObjectId = "00000000-0000-0000-aaaa-000000000002";
        _identity.Username = "someone-else@example.test";
        (exit, output) = await Run(a, "sync", "onedrive", "login", "--client-id", ClientId);
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(output, Does.Contain("different Microsoft account"));
        Assert.That(File.ReadAllText(Path.Combine(a.OneDriveDirectory, "connection.json")), Is.EqualTo(connection));
        Assert.That((await Run(a, "sync", "onedrive", "status")).Exit, Is.EqualTo(ExitCodes.Success),
            "The discarded sign-in left the connected account usable.");
    }

    [Test]
    public async Task ExpiredSessionsRequireAnExplicitSignIn()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        _identity.ExpiresIn = 0;
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        _identity.RefreshError = "invalid_grant";
        int signIns = _identity.DeviceCodeRequests;

        (int exit, string output) = await Run(a, "sync", "onedrive", "run");
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(output, Does.Contain("sync onedrive login"));
        (exit, output) = await Run(a, "sync", "onedrive", "status");
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(output, Does.Contain("AuthenticationRequired"));
        Assert.That(_identity.DeviceCodeRequests, Is.EqualTo(signIns), "Synchronization never starts an interactive sign-in.");
        Assert.That(_graph.Paths(), Is.Empty);
    }

    [Test]
    public async Task UnavailableSecureStorageLeavesNoConnection()
    {
        ApplicationPaths a = Installation("a");
        _caches["a"] = new MemoryTokenCache
        {
            RegistrationFailure = new OneDriveException(OneDriveFailure.SecureStorageUnavailable, "No secret service is available.")
        };
        (int exit, string output) = await Run(a, "sync", "onedrive", "login", "--client-id", ClientId);
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(output, Does.Contain("No secret service"));
        Assert.That(_caches["a"].Data, Is.Null);
        Assert.That(Directory.Exists(a.OneDriveDirectory) ? Directory.GetFiles(a.OneDriveDirectory, "*", SearchOption.AllDirectories) : [],
            Is.Empty, "Nothing, and in particular no plaintext credential, is written.");
    }

    [Test]
    public async Task TheDefaultSignInRequestsOnlyTheAppFolderPermission()
    {
        ApplicationPaths a = Installation("a");
        (int exit, string output) = await Run(a, "sync", "onedrive", "login", "--client-id", ClientId);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Requesting delegated permission: Files.ReadWrite.AppFolder.").And.Not.Contain("WARNING"));
        Assert.That(FileScopesRequested(), Has.All.EqualTo("Files.ReadWrite.AppFolder"));
        Assert.That(File.ReadAllText(Path.Combine(a.OneDriveDirectory, "connection.json")), Does.Contain("\"AppFolder\""));
        Assert.That((await Run(a, "sync", "onedrive", "status")).Output,
            Does.Contain("Authorization mode: AppFolder (Files.ReadWrite.AppFolder)."));
    }

    [Test]
    public async Task FullDriveIsAnExplicitWarnedChoiceThatStaysInsideTheAppFolder()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        (int exit, string output) = await Run(a, "sync", "onedrive", "login", "--client-id", ClientId, "--full-drive");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        int warning = output.IndexOf("WARNING: --full-drive", StringComparison.Ordinal);
        Assert.That(warning, Is.GreaterThanOrEqualTo(0), output);
        Assert.That(warning, Is.LessThan(output.IndexOf("TESTCODE", StringComparison.Ordinal)),
            "The broader access is explained before the user authenticates.");
        Assert.That(FileScopesRequested(), Has.All.EqualTo("Files.ReadWrite"));

        int refreshes = _identity.RequestedScopes.Count;
        (exit, output) = await Run(a, "sync", "onedrive", "run");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(FileScopesRequested().Skip(refreshes), Has.All.EqualTo("Files.ReadWrite"));
        Assert.That((await Run(a, "sync", "onedrive", "status")).Output,
            Does.Contain("Authorization mode: FullDrive (Files.ReadWrite)."));

        string appFolder = $"v1.0/drives/{_graph.DriveId}/items/{_graph.AppRootId}";
        string collection = $"v1.0/drives/{_graph.DriveId}/items/{_graph.IdOf("sync")}";
        Assert.That(_graph.Requests.Where(request => request.Uri.Host == FakeGraph.GraphHost)
                .Select(request => request.Uri.AbsolutePath.TrimStart('/'))
                .Where(path => path != "v1.0/me/drive/special/approot"),
            Has.All.StartsWith(appFolder).Or.StartsWith(collection),
            "The broader token is still only used inside the verified app folder and its pinned collection.");
    }

    [Test]
    public async Task ChangingTheAuthorizationModeKeepsTheLocationAndCheckpoints()
    {
        ApplicationPaths a = Installation("a"), b = Installation("b");
        Seed(a, Craft("a-1"));
        Seed(b, Craft("b-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(b, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "run")).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(b, "sync", "onedrive", "run")).Exit, Is.EqualTo(ExitCodes.Success));
        string location = Location((await Run(a, "sync", "onedrive", "status")).Output);

        (int exit, string output) = await Run(a, "sync", "onedrive", "login", "--client-id", ClientId, "--full-drive");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Changing the authorization mode from AppFolder to FullDrive"));
        (exit, output) = await Run(a, "sync", "onedrive", "status");
        Assert.That(output, Does.Contain("Authorization mode: FullDrive"));
        Assert.That(Location(output), Is.EqualTo(location), "The permission is a capability of the connection, not its identity.");

        // Existing checkpoints remain valid: only the journal entries recorded since the last run are published and
        // only the peer's new batch is imported, exactly as without the mode change.
        (exit, output) = await Run(a, "sync", "onedrive", "run");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Published: 1 batches, 1 changes.").And.Contain("Imported: 1 batches, 1 canonical changes"));
        Assert.That(Crafts(a), Is.EquivalentTo(new[] { "a-1", "b-1" }));
        (exit, output) = await Run(a, "sync", "onedrive", "run");
        Assert.That(output, Does.Contain("Published: 0 batches").And.Contain("Imported: 0 batches"), output);

        _identity.UserObjectId = "00000000-0000-0000-aaaa-000000000002";
        _identity.Username = "someone-else@example.test";
        (exit, output) = await Run(a, "sync", "onedrive", "login", "--client-id", ClientId);
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(output, Does.Contain("different Microsoft account"), "A different account stays isolated in either mode.");
    }

    [Test]
    public async Task APermissionFailureNeverEscalatesTheAuthorizationMode()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        string connection = File.ReadAllText(Path.Combine(a.OneDriveDirectory, "connection.json"));
        int signIns = _identity.DeviceCodeRequests;
        _graph.Intercept = request => request.Method == HttpMethod.Post
            ? FakeGraph.Error(System.Net.HttpStatusCode.Forbidden, "accessDenied")
            : null;

        (int exit, string output) = await Run(a, "sync", "onedrive", "run");
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(output, Does.Contain("PermissionDenied").Or.Contain("consent"));
        Assert.That(FileScopesRequested(), Has.None.EqualTo("Files.ReadWrite"));
        Assert.That(_identity.DeviceCodeRequests, Is.EqualTo(signIns));
        Assert.That(File.ReadAllText(Path.Combine(a.OneDriveDirectory, "connection.json")), Is.EqualTo(connection));
    }

    [Test]
    public async Task ConnectionsWithoutAnAuthorizationModeRemainAppFolder()
    {
        ApplicationPaths a = Installation("a");
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        string file = Path.Combine(a.OneDriveDirectory, "connection.json");
        System.Text.Json.Nodes.JsonObject json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.That(json.Remove("accessMode"), Is.True);
        File.WriteAllText(file, json.ToJsonString());
        int requests = _identity.RequestedScopes.Count;

        (int exit, string output) = await Run(a, "sync", "onedrive", "status");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Authorization mode: AppFolder (Files.ReadWrite.AppFolder)."));
        Assert.That(FileScopesRequested().Skip(requests), Has.All.EqualTo("Files.ReadWrite.AppFolder"));
    }

    [Test]
    public async Task TheOfficialApplicationIsTheDefaultAndConnectionsKeepTheirOwn()
    {
        // A connection made through a custom registration keeps using it when --client-id is omitted later.
        ApplicationPaths custom = Installation("custom");
        Seed(custom, Craft("c-1"));
        Assert.That((await Run(custom, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        (int exit, string output) = await Run(custom, "sync", "onedrive", "login");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(LoadConnection(custom).ClientId, Is.EqualTo(ClientId), "The existing application was reused, not replaced.");
        Assert.That((await Run(custom, "sync", "onedrive", "run")).Exit, Is.EqualTo(ExitCodes.Success));

        // A new connection without --client-id uses the official Artisan Logbook registration.
        _identity.ClientId = OneDriveConnection.DefaultClientId;
        ApplicationPaths official = Installation("official");
        Seed(official, Craft("o-1"));
        (exit, output) = await Run(official, "sync", "onedrive", "login");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Requesting delegated permission: Files.ReadWrite.AppFolder"), "AppFolder stays the default.");
        Assert.That(LoadConnection(official).ClientId, Is.EqualTo(OneDriveConnection.DefaultClientId));
        Assert.That(LoadConnection(official).AccessMode, Is.EqualTo(OneDriveAccessMode.AppFolder));
        (exit, output) = await Run(official, "sync", "onedrive", "run");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);

        // The custom connection is never switched to the official application implicitly.
        (exit, output) = await Run(custom, "sync", "onedrive", "login", "--client-id", OneDriveConnection.DefaultClientId);
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(output, Does.Contain("different application"));
    }

    [Test]
    public async Task FailedRequestsAreDiagnosableWithoutRevealingSecrets()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        _graph.Intercept = request =>
        {
            if (request.Method != HttpMethod.Post || !request.RequestUri!.AbsolutePath.EndsWith("/createUploadSession", StringComparison.Ordinal))
                return null;
            HttpResponseMessage response = FakeGraph.Error(System.Net.HttpStatusCode.BadRequest, "invalidRequest");
            response.Headers.TryAddWithoutValidation("request-id", "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
            return response;
        };

        (int exit, string output) = await Run(a, "sync", "onedrive", "run");
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(output, Does.Contain("rejected the request to create an upload session (HTTP 400, invalidRequest)")
            .And.Contain("request-id: aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee").And.Contain("sync onedrive run --diagnostics"));
        Assert.That(output, Does.Not.Contain("OneDrive request diagnostics"), "Normal output stays concise.");

        (exit, output) = await Run(a, "sync", "onedrive", "run", "--diagnostics");
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(output, Does.Contain("OneDrive request diagnostics (AppFolder authorization;"));
        string failed = output.Split('\n').Single(line => line.TrimStart().StartsWith("FAILED ", StringComparison.Ordinal));
        Assert.That(failed, Does.Contain($"POST /v1.0/drives/drive-1/items/{_graph.IdOf("sync")}:/artisan-logbook-sync.json:/createUploadSession -> HTTP 400")
            .And.Contain("error invalidRequest").And.Contain("operation create an upload session").And.Contain("authorization AppFolder")
            .And.Contain("\"name\":\"artisan-logbook-sync.json\"").And.Not.Contain("fileSize").And.Contain("request-id aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee").And.Contain("client-request-id "));
        Assert.That(output, Does.Not.Contain("Bearer").And.Not.Contain(FakeGraph.SecretMarker));
        foreach (string token in _identity.IssuedTokens)
            Assert.That(output, Does.Not.Contain(token));
    }

    [Test]
    public async Task DiagnoseProbesUploadSessionsInAnIsolatedFolder()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "onedrive", "run")).Exit, Is.EqualTo(ExitCodes.Success));
        IReadOnlyList<string> remote = _graph.Paths();
        IReadOnlyDictionary<string, string> sync = _graph.Snapshot("sync");
        string status = SyncStatus(a);
        _graph.AllowDiagnosticAliases = true;

        (int exit, string output) = await Run(a, "sync", "onedrive", "diagnose");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Authorization mode: AppFolder").And.Contain("[PASSED] production:")
            .And.Contain("[PASSED] end-to-end:").And.Contain("[PASSED] nested-end-to-end:")
            .And.Contain("[PASSED] cleanup:").And.Contain("isolated app-folder folder 'diagnostics-")
            .And.Contain("[EXPECTED FAILURE] legacy-file-size:").And.Contain("publication path work"));
        Assert.That(output, Does.Not.Contain(FakeGraph.SecretMarker).And.Not.Contain("Bearer"));
        Assert.That(_graph.Paths(), Is.EqualTo(remote));
        Assert.That(_graph.Snapshot("sync"), Is.EqualTo(sync));
        Assert.That(SyncStatus(a), Is.EqualTo(status), "Local checkpoints are untouched.");

        _graph.Intercept = request => request.Method == HttpMethod.Post
            && request.RequestUri!.AbsolutePath.EndsWith("/second.json:/createUploadSession", StringComparison.Ordinal)
            ? FakeGraph.Error(System.Net.HttpStatusCode.BadRequest, "invalidRequest") : null;
        (exit, output) = await Run(a, "sync", "onedrive", "diagnose");
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(output, Does.Contain("[PASSED] end-to-end:").And.Contain("[FAILED] nested-end-to-end:")
            .And.Contain("publication path FAILED"));

        // A rejected production request fails the command and points to the deliberate FullDrive comparison.
        _graph.Intercept = request => request.Method == HttpMethod.Post
            && request.RequestUri!.AbsolutePath.EndsWith("/createUploadSession", StringComparison.Ordinal)
            ? FakeGraph.Error(System.Net.HttpStatusCode.BadRequest, "invalidRequest") : null;
        (exit, output) = await Run(a, "sync", "onedrive", "diagnose");
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(output, Does.Contain("[FAILED] production:").And.Contain("HTTP 400").And.Contain("FullDrive")
            .And.Contain("publication path FAILED"));
        Assert.That(LoadConnection(a).AccessMode, Is.EqualTo(OneDriveAccessMode.AppFolder), "The mode is never changed automatically.");
        Assert.That(_graph.Paths(), Is.EqualTo(remote));
    }

    private string SyncStatus(ApplicationPaths paths) => Run(paths, "sync", "status").GetAwaiter().GetResult().Output;

    private OneDriveConnection LoadConnection(ApplicationPaths paths) =>
        new OneDriveConnectionStore(paths.OneDriveDirectory).Load() ?? throw new AssertionException("Not connected.");

    [Test]
    public async Task InvalidInvocationsAndHelpNeitherAuthenticateNorTouchStorage()
    {
        ApplicationPaths a = Installation("a");
        string[][] invocations =
        [
            ["sync", "--onedrive"],
            ["sync", "--onedrive", "--diagnostics"],
            ["sync", "onedrive", "bogus"],
            ["sync", "onedrive", "run", "--directory", _directory],
            ["sync", "onedrive", "run", "--browser"],
            ["sync", "onedrive", "run", "--target-batch-mib", "0"],
            ["sync", "onedrive", "run", "extra"],
            ["sync", "onedrive", "login", "--client-id", "not-a-guid"],
            ["sync", "onedrive", "login", "--client-id", "00000000-0000-0000-0000-000000000000"],
            ["sync", "onedrive", "login", "--client-id"],
            ["sync", "onedrive", "login", "--diagnostics"],
            ["sync", "onedrive", "login", "--database", "history.duckdb"],
            ["sync", "onedrive", "status", "--diagnostics"],
            ["sync", "onedrive", "status", "--target-batch-mib", "8"],
            ["sync", "onedrive", "logout", "--browser"],
            ["sync", "onedrive", "diagnose", "--diagnostics"],
            ["sync", "onedrive", "diagnose", "--reinitialize"],
            ["sync", "status", "--diagnostics"],
            ["sync", "directory", "run", _directory, "--diagnostics"],
            ["sync", "directory", "status", _directory, "--keep"],
            ["sync", "onedrive", "--diagnostics"],
            ["sync", "onedrive"]
        ];
        foreach (string[] invocation in invocations)
        {
            (int exit, string output) = await Run(a, invocation);
            Assert.That(exit, Is.EqualTo(ExitCodes.Usage), () => $"{string.Join(' ', invocation)}: {output}");
        }
        string[][] helps =
        [
            ["sync", "--help"], ["sync", "onedrive", "--help"], ["sync", "onedrive", "run", "--help"],
            ["sync", "onedrive", "login", "--help"], ["sync", "onedrive", "status", "--help"],
            ["sync", "onedrive", "diagnose", "--help"], ["sync", "onedrive", "logout", "--help"]
        ];
        foreach (string[] help in helps)
        {
            (int exit, string output) = await Run(a, help);
            Assert.That(exit, Is.EqualTo(ExitCodes.Success), () => $"{string.Join(' ', help)}: {output}");
        }
        Assert.That(_identity.DeviceCodeRequests, Is.Zero);
        Assert.That(_identity.RequestedScopes, Is.Empty);
        Assert.That(_graph.Requests, Is.Empty);
        Assert.That(Directory.Exists(a.OneDriveDirectory), Is.False);
        Assert.That(Directory.Exists(a.SynchronizationDirectory), Is.False);
        Assert.That(File.Exists(a.ResolveDatabase(null)), Is.False);
    }

    private IEnumerable<string> FileScopesRequested() =>
        _identity.RequestedScopes.Select(scopes => scopes.Split(' ').Single(scope => scope.StartsWith("Files.", StringComparison.Ordinal)));

    private static string Location(string output) =>
        output.Split('\n').Single(line => line.StartsWith("Location: ", StringComparison.Ordinal)).Trim();

    private ApplicationPaths Installation(string name)
    {
        string data = Path.Combine(_directory, name);
        Directory.CreateDirectory(data);
        return new(CompanionPlatform.Linux, data, data, null, _directory, data);
    }

    private OneDriveEnvironment Environment(ApplicationPaths paths)
    {
        string name = Path.GetFileName(paths.DataDirectory);
        if (!_caches.TryGetValue(name, out MemoryTokenCache? cache))
            _caches[name] = cache = new MemoryTokenCache();
        return new OneDriveEnvironment
        {
            TokenCache = _ => cache,
            AuthenticationOptions = _identity.Options,
            HttpClient = () => new HttpClient(_graph, disposeHandler: false),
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

    private static string[] Crafts(ApplicationPaths paths)
    {
        using Store store = new(paths.ResolveDatabase(null));
        return [.. store.ReadAll().Select(craft => craft.Identity.Observation)];
    }

    private async Task<(int Exit, string Output)> Run(ApplicationPaths paths, params string[] args)
    {
        TestConsole console = new();
        console.Profile.Width = 1000;
        int exit = await CompanionCommandApp.Create(console, paths, installationHints: [], oneDrive: Environment(paths)).RunAsync(args);
        return (exit, console.Output);
    }
}
