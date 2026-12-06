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
    private const string ClientId = "11111111-2222-3333-4444-555555555555";
    private string _directory = null!;
    private FakeGraph _graph = null!;
    private FakeIdentity _identity = null!;
    private readonly Dictionary<string, MemoryTokenCache> _caches = [];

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
        Assert.That(output, Does.Contain("Signed in as player@example.test").And.Contain("not enabled automatically"));
        Assert.That(output, Does.Contain("enter the code"), "The device-code instructions are shown to the user.");
        Assert.That(File.Exists(Path.Combine(a.OneDriveDirectory, "connection.json")), Is.True);
        Assert.That(_graph.Paths(), Is.Empty, "Signing in does not start synchronization.");
        Assert.That((await Run(b, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        int signIns = _identity.DeviceCodeRequests;

        (exit, output) = await Run(a, "sync", "--onedrive");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Published: 1 batches"));
        (exit, output) = await Run(b, "sync", "--onedrive");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("crafts inserted 2"));
        Assert.That((await Run(a, "sync", "--onedrive")).Output, Does.Contain("crafts inserted 1"));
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
        Assert.That((await Run(a, "sync", "--directory", shared)).Exit, Is.EqualTo(ExitCodes.Success));
    }

    [Test]
    public async Task LogoutRemovesCredentialsButKeepsRemoteHistory()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1"));
        Assert.That((await Run(a, "sync", "onedrive", "login", "--client-id", ClientId)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "--onedrive")).Exit, Is.EqualTo(ExitCodes.Success));
        int objects = _graph.Paths().Count;

        (int exit, string output) = await Run(a, "sync", "onedrive", "logout");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("removed 1 cached account").And.Contain("were kept"));
        Assert.That(_graph.Paths(), Has.Count.EqualTo(objects));
        Assert.That(File.Exists(Path.Combine(a.OneDriveDirectory, "connection.json")), Is.False);

        (exit, output) = await Run(a, "sync", "--onedrive");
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

        (int exit, string output) = await Run(a, "sync", "--onedrive");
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
    public async Task InvalidInvocationsAreUsageErrors()
    {
        ApplicationPaths a = Installation("a");
        string[][] invocations =
        [
            ["sync", "--onedrive", "--directory", _directory],
            ["sync", "--onedrive", "--directory"],
            ["sync", "onedrive", "login"],
            ["sync", "onedrive", "login", "--client-id", "not-a-guid"],
            ["sync", "onedrive", "status", "--directory", _directory],
            ["sync", "onedrive", "logout", "--onedrive"],
            ["sync", "status", "--onedrive"]
        ];
        foreach (string[] invocation in invocations)
        {
            (int exit, string output) = await Run(a, invocation);
            Assert.That(exit, Is.EqualTo(ExitCodes.Usage), () => $"{string.Join(' ', invocation)}: {output}");
        }
        Assert.That(_identity.DeviceCodeRequests, Is.Zero);
    }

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
        console.Profile.Width = 400;
        int exit = await CompanionCommandApp.Create(console, paths, installationHints: [], oneDrive: Environment(paths)).RunAsync(args);
        return (exit, console.Output);
    }
}
