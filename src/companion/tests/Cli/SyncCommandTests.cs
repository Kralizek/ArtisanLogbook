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

        (int exit, string output) = await Run(a, "sync", "directory", "run", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Synchronization completed.").And.Contain("Published: 1 batches"));

        (exit, output) = await Run(b, "sync", "directory", "run", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("crafts inserted 2"));

        (exit, output) = await Run(a, "sync", "directory", "run", _shared);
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
        Assert.That((await Run(a, "sync", "directory", "run", _shared)).Exit, Is.EqualTo(ExitCodes.Success));

        (int exit, string output) = await Run(b, "sync", "directory", "run", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(output, Does.Contain("completed with issues").And.Contain("1 conflicting"));
        using Store store = new(b.ResolveDatabase(null));
        Assert.That(store.ReadAll().Single().RecipeId, Is.EqualTo(8));
    }

    [Test]
    public async Task InvalidInvocationsAreUsageErrorsAndNeverSynchronize()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1", 7));
        string[][] invocations =
        [
            ["sync"],
            ["sync", "directory"],
            ["sync", "directory", "run"],
            ["sync", "directory", "run", ""],
            ["sync", "directory", "run", _shared, "extra"],
            ["sync", "directory", "run", _shared, "--target-batch-mib", "0"],
            ["sync", "directory", "run", _shared, "--target-batch-mib", "1025"],
            ["sync", "directory", "run", _shared, "--target-batch-mib", "many"],
            ["sync", "directory", "run", _shared, "--client-id", "11111111-2222-3333-4444-555555555555"],
            ["sync", "directory", "status"],
            ["sync", "directory", "status", _shared, "--database", "history.duckdb"],
            ["sync", "directory", "bogus", _shared],
            ["sync", _shared],
            ["sync", "--directory"],
            ["sync", "--directory", _shared, "--target-batch-mib", "0"],
            ["sync", "--directory", _shared, "--diagnostics"],
            ["sync", "--target-batch-mib", "8"],
            ["sync", "status", "extra"],
            ["sync", "status", "--database", "history.duckdb"],
            ["sync", "status", "--target-batch-mib", "8"],
            ["sync", "directory", "enable"],
            ["sync", "directory", "enable", _shared, "--interval", "59"],
            ["sync", "directory", "enable", _shared, "--interval", "86401"],
            ["sync", "directory", "enable", _shared, "--target-batch-mib", "0"],
            ["sync", "onedrive", "enable", _shared],
            ["sync", "disable", "--interval", "300"],
            ["serve", "--sync-interval", "59"],
            ["serve", "--sync", "maybe"]
        ];
        foreach (string[] invocation in invocations)
        {
            (int exit, string output) = await Run(a, invocation);
            Assert.That(exit, Is.EqualTo(ExitCodes.Usage), () => $"{string.Join(' ', invocation)}: {output}");
        }
        Assert.That(Directory.Exists(a.SynchronizationDirectory), Is.False);
        Assert.That(Directory.EnumerateFileSystemEntries(_shared), Is.Empty);

        (int bareExit, string guidance) = await Run(a, "sync");
        Assert.That(bareExit, Is.EqualTo(ExitCodes.Usage));
        Assert.That(guidance, Does.Contain("onedrive").And.Contain("directory").And.Contain("status")
            .And.Not.Contain("--directory"));

        (int exit2, string status) = await Run(a, "sync", "status");
        Assert.That(exit2, Is.EqualTo(ExitCodes.Success), status);
        Assert.That(status, Does.Contain("has not synchronized yet"));
    }

    [Test]
    public async Task AutomaticSynchronizationIsExplicitlyEnabledDisabledAndShown()
    {
        ApplicationPaths a = Installation("a");
        (int exit, string output) = await Run(a, "sync", "status");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Automatic synchronization: off").And.Contain("sync directory enable <PATH>"));

        string unavailable = Path.Combine(_directory, "missing");
        (exit, output) = await Run(a, "sync", "directory", "enable", unavailable);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Automatic synchronization enabled").And.Contain("Restart a running 'artisanlogbook serve'"));
        Assert.That(new CompanionSettingsStore(a).Load().Settings!.Synchronization!.Directory, Is.EqualTo(unavailable));
        Assert.That(Directory.Exists(unavailable), Is.False, "Configuration does not create a missing or disconnected share.");
        (exit, output) = await Run(a, "sync", "directory", "run", unavailable);
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(Directory.Exists(unavailable), Is.False, "A failed manual attempt does not create the share.");

        (exit, output) = await Run(a, "sync", "directory", "enable", a.DataDirectory);
        Assert.That(exit, Is.Not.EqualTo(ExitCodes.Success), output);

        (exit, output) = await Run(a, "sync", "directory", "enable", _shared, "--interval", "600");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("every 600 seconds").And.Contain("Restart a running 'artisanlogbook serve'"));
        SynchronizationSettings saved = new CompanionSettingsStore(a).Load().Settings!.Synchronization!;
        Assert.That(saved, Is.EqualTo(new SynchronizationSettings
        {
            Enabled = true,
            Provider = SynchronizationProvider.Directory,
            Directory = _shared,
            IntervalSeconds = 600
        }));
        Assert.That(Directory.EnumerateFileSystemEntries(_shared), Is.Empty);
        (exit, output) = await Run(a, "sync", "status");
        Assert.That(output, Does.Contain($"Automatic synchronization: on (directory {_shared}, every 600 seconds, target batch 8 MiB; saved preference)"));

        (exit, output) = await Run(a, "sync", "onedrive", "enable", "--target-batch-mib", "16");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("not connected to OneDrive yet").And.Contain("sync onedrive login"));
        saved = new CompanionSettingsStore(a).Load().Settings!.Synchronization!;
        Assert.That((saved.Provider, saved.Directory, saved.IntervalSeconds, saved.TargetBatchMebibytes),
            Is.EqualTo((SynchronizationProvider.OneDrive, (string?)null, 600, 16)), "One destination; other preferences are kept.");

        (exit, output) = await Run(a, "sync", "disable");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(new CompanionSettingsStore(a).Load().Settings!.Synchronization!.Enabled, Is.False);
        Assert.That((await Run(a, "sync", "status")).Output, Does.Contain("Automatic synchronization: off (saved preference; destination: OneDrive)"));
        Assert.That((await Run(a, "sync", "disable")).Output, Does.Contain("already disabled"));

        (exit, output) = await Run(a, "serve", "--help");
        Assert.That(output, Does.Contain("--sync <BOOL>").And.Contain("--sync-interval <SECONDS>"));
    }

    [Test]
    public async Task HelpDescribesEachActionWithoutRecommendingTheLegacySyntax()
    {
        ApplicationPaths a = Installation("a");
        (int exit, string output) = await Run(a, "sync", "directory", "--help");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("shared directory").And.Contain("run <PATH>").And.Contain("status <PATH>"));

        (exit, output) = await Run(a, "sync", "directory", "run", "--help");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("<PATH>").And.Contain("--database").And.Contain("--target-batch-mib")
            .And.Contain("--reinitialize").And.Not.Contain("--diagnostics"));

        (exit, output) = await Run(a, "sync", "--help");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("onedrive").And.Contain("directory").And.Contain("status")
            .And.Not.Contain("--directory").And.Not.Contain("--target-batch-mib"));

        (exit, output) = await Run(a, "sync", "onedrive", "--help");
        Assert.That(output, Does.Contain("diagnose").And.Contain("without synchronizing").And.Contain("run --diagnostics"));
        (exit, output) = await Run(a, "sync", "onedrive", "run", "--help");
        Assert.That(output, Does.Contain("--diagnostics").And.Contain("sync onedrive diagnose").And.Not.Contain("--client-id"));
        Assert.That(Directory.Exists(a.SynchronizationDirectory), Is.False);
    }

    [Test]
    public async Task LegacyDirectorySyntaxStillSynchronizesWithADeprecationWarning()
    {
        ApplicationPaths a = Installation("a"), b = Installation("b");
        Seed(a, Craft("a-1", 7));
        (int exit, string output) = await Run(a, "sync", "--directory", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("'sync --directory <PATH>' is deprecated").And.Contain("sync directory run <PATH>")
            .And.Contain("Published: 1 batches"));

        (exit, output) = await Run(b, "sync", "--target-batch-mib", "2", $"--directory={_shared}",
            "--database", b.ResolveDatabase(null));
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("deprecated").And.Contain("crafts inserted 1"));

        // The legacy form resolves the same location, so the new form continues from its checkpoints.
        (exit, output) = await Run(b, "sync", "directory", "run", "shared");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Not.Contain("deprecated").And.Contain("Imported: 0 batches"));
    }

    [TestCase("shared dir")]
    [TestCase("status")]
    [TestCase("run")]
    [TestCase("onedrive")]
    [TestCase("directory")]
    public async Task DirectoryPathsWithSpacesOrCommandNamesAreArguments(string name)
    {
        string shared = Path.Combine(_directory, name);
        Directory.CreateDirectory(shared);
        ApplicationPaths a = Installation("i-a"), b = Installation("i-b");
        Seed(a, Craft("a-1", 7));

        (int exit, string output) = await Run(a, "sync", "directory", "run", name);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        (exit, output) = await Run(b, "sync", "--directory", name);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("crafts inserted 1"));

        (exit, output) = await Run(a, "sync", "directory", "status", name);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain($"Location {shared}:"));
    }

    [Test]
    public async Task DirectoryStatusReportsOnlyTheNamedDirectoryWithoutReadingIt()
    {
        ApplicationPaths a = Installation("a");
        Seed(a, Craft("a-1", 7));
        string other = Path.Combine(_directory, "other");
        Directory.CreateDirectory(other);

        (int exit, string output) = await Run(a, "sync", "directory", "status", _shared);
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain($"has not synchronized with {_shared} yet"));

        Assert.That((await Run(a, "sync", "directory", "run", _shared)).Exit, Is.EqualTo(ExitCodes.Success));
        Assert.That((await Run(a, "sync", "directory", "run", other)).Exit, Is.EqualTo(ExitCodes.Success));
        Directory.Delete(_shared, recursive: true);

        (exit, output) = await Run(a, "sync", "directory", "status", "shared");
        Assert.That(exit, Is.EqualTo(ExitCodes.Success), output);
        Assert.That(output, Does.Contain("Device:").And.Contain($"Location {_shared}:").And.Contain("Publishing stream")
            .And.Not.Contain($"Location {other}:"));
        Assert.That(Directory.Exists(_shared), Is.False);

        (exit, output) = await Run(a, "sync", "status");
        Assert.That(output, Does.Contain($"Location {_shared}:").And.Contain($"Location {other}:"));
        Directory.CreateDirectory(_shared);
    }

    [Test]
    public async Task UnsupportedSharedDirectoryIsRejected()
    {
        ApplicationPaths a = Installation("a");
        File.WriteAllText(Path.Combine(_shared, "artisan-logbook-sync.json"), """{"protocol":"artisan-logbook-sync","version":99}""");
        (int exit, string output) = await Run(a, "sync", "directory", "run", _shared);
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
