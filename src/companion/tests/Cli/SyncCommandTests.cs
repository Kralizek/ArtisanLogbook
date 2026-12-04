using ArtisanLogbook.Cli;
using ArtisanLogbook.History;
using ArtisanLogbook.Runtime;

using NUnit.Framework;

using Spectre.Console.Testing;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace Tests.Cli;

[TestFixture]
public sealed class SyncCommandTests
{
    private static readonly GameContext Retail = new(GameProject.Retail);
    private string _directory = null!;
    private string _shared = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ArtisanLogbook.Sync.Cli.Tests", Guid.NewGuid().ToString("N"));
        _shared = Path.Combine(_directory, "shared");
        Directory.CreateDirectory(_shared);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public async Task TwoInstallationsSynchronizeThroughASharedDirectory()
    {
        ApplicationPaths a = Installation("a"), b = Installation("b");
        Seed(a, Craft("a-1", 7), Craft("a-2", 7));
        Seed(b, Craft("b-1", 7));

        (int exit, string output) = await Run(a, "sync", "--directory", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Synchronization completed.").And.Contain("Published: 1 batches"));

        (exit, output) = await Run(b, "sync", "--directory", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("crafts inserted 2"));

        (exit, output) = await Run(a, "sync", "--directory", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("crafts inserted 1"));
        Assert.That(Crafts(a), Is.EquivalentTo(new[] { "a-1", "a-2", "b-1" }));
        Assert.That(Crafts(b), Is.EquivalentTo(new[] { "a-1", "a-2", "b-1" }));

        (exit, output) = await Run(b, "sync", "status");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Device:").And.Contain("Publishing stream").And.Contain("Consumed stream"));
    }

    [Test]
    public async Task ConflictingFactsAreReportedAsRejectedWithoutChangingHistory()
    {
        ApplicationPaths a = Installation("a"), b = Installation("b");
        Seed(a, Craft("shared", 7));
        Seed(b, Craft("shared", 8));
        Assert.That((await Run(a, "sync", "--directory", _shared)).Exit, Is.EqualTo(ExitCodes.Success));

        (int exit, string output) = await Run(b, "sync", "--directory", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(output, Does.Contain("completed with issues").And.Contain("1 conflicting"));
        using Store store = new(b.ResolveDatabase(null));
        Assert.That(store.ReadAll().Single().RecipeId, Is.EqualTo(8));
    }

    [Test]
    public async Task InvalidInvocationsAreUsageErrors()
    {
        ApplicationPaths a = Installation("a");
        Assert.That((await Run(a, "sync")).Exit, Is.EqualTo(ExitCodes.Usage));
        Assert.That((await Run(a, "sync", "--directory", _shared, "--target-batch-mib", "0")).Exit, Is.EqualTo(ExitCodes.Usage));

        (int exit, string output) = await Run(a, "sync", "status");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("has not synchronized yet"));
    }

    [Test]
    public async Task UnsupportedSharedDirectoryIsRejected()
    {
        ApplicationPaths a = Installation("a");
        File.WriteAllText(Path.Combine(_shared, "artisan-logbook-sync.json"), """{"protocol":"artisan-logbook-sync","version":99}""");
        (int exit, string output) = await Run(a, "sync", "--directory", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(output, Does.Contain("Synchronization rejected"));
    }

    private ApplicationPaths Installation(string name)
    {
        string data = Path.Combine(_directory, name);
        Directory.CreateDirectory(data);
        return new(CompanionPlatform.Linux, data, data, null, _directory, data);
    }

    private static CraftObservation Craft(string id, int recipe) =>
        new(new("opaque:origin", id), Retail, new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero), recipe, new("character:Test"));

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

    private static async Task<(int Exit, string Output)> Run(ApplicationPaths paths, params string[] args)
    {
        TestConsole console = new();
        console.Profile.Width = 400;
        int exit = await CompanionCommandApp.Create(console, paths, installationHints: []).RunAsync(args);
        return (exit, console.Output);
    }
}
