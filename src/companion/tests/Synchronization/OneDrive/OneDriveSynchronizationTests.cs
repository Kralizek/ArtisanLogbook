using ArtisanLogbook.History;
using ArtisanLogbook.RemoteStorage;
using ArtisanLogbook.RemoteStorage.OneDrive;
using ArtisanLogbook.Synchronization;

using NUnit.Framework;

using Tests.Synchronization;

using static Tests.Synchronization.Crafts;

namespace Tests.OneDrive;

/// <summary>
/// Real C08 synchronization between independent DuckDB installations through the OneDrive provider, with Microsoft
/// Graph emulated by <see cref="FakeGraph"/>.
/// </summary>
[TestFixture]
public sealed class OneDriveSynchronizationTests
{
    private static readonly OneDriveConnection Connection = new()
    {
        ClientId = "11111111-2222-3333-4444-555555555555",
        AccountId = "00000000-0000-0000-aaaa-000000000001.9188040d-6c67-4c5b-b112-36a304b66dad",
        DriveId = "drive-1",
        AppFolderId = "approot-1"
    };

    private readonly List<Device> _devices = [];
    private string _root = null!;
    private FakeGraph _graph = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "artisan-onedrive-sync-tests", Guid.NewGuid().ToString("N"));
        _graph = new FakeGraph { PageSize = 2 };
    }

    [TearDown]
    public void TearDown()
    {
        Assert.That(_graph.Violations, Is.Empty);
        foreach (Device device in _devices)
            device.Dispose();
        _graph.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private Device NewDevice(string name)
    {
        Device device = new(_root, name);
        _devices.Add(device);
        return device;
    }

    private Task<SyncSummary> SyncAsync(Device device, IOneDriveAccessTokenSource? tokens = null,
        OneDriveStorageOptions? options = null) =>
        device.Service(_graph.Storage(tokens, (options ?? new()) with
        {
            ExpectedDriveId = Connection.DriveId,
            ExpectedAppFolderId = Connection.AppFolderId,
            StagingDirectory = Path.Combine(device.Root, "onedrive-staging")
        }), Connection.LocationIdentity).SynchronizeAsync(CancellationToken.None);

    private async Task<SyncSummary> SyncOkAsync(Device device, OneDriveStorageOptions? options = null)
    {
        SyncSummary summary = await SyncAsync(device, options: options);
        Assert.That(summary.Outcome, Is.EqualTo(SyncOutcome.Completed), () => summary.Error ?? string.Join("; ", summary.Issues));
        return summary;
    }

    private async Task QuiesceAsync(params Device[] devices)
    {
        // Devices relay history they import, so convergence may take a few rounds before nothing moves.
        for (int round = 0; round < 5; round++)
        {
            int moved = 0;
            foreach (Device device in devices)
            {
                SyncSummary summary = await SyncOkAsync(device);
                moved += summary.PublishedBatches + summary.ImportedBatches;
            }
            if (moved == 0)
                return;
        }
        Assert.Fail("The installations did not quiesce.");
    }

    private string Payload(SyncSummary summary, long sequence) => $"sync/streams/{summary.StreamId:N}/{sequence:D12}.alhistory";

    private int PayloadDownloads() => _graph.Requests.Count(request =>
        request.Uri.AbsolutePath.EndsWith(".alhistory:/content", StringComparison.Ordinal));

    // 26 and 27 and 29
    [Test]
    public async Task IndependentInstallationsConvergeIncrementallyAndReplayIsANoOp()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"), Craft("a", "2"));
        b.Write(Craft("b", "1"));

        SyncSummary first = await SyncOkAsync(a);
        Assert.That(first.PublishedBatches, Is.EqualTo(1));
        Assert.That(_graph.Exists("sync/artisan-logbook-sync.json"), Is.True);
        Assert.That((await SyncOkAsync(b)).InsertedCrafts, Is.EqualTo(2));
        Assert.That((await SyncOkAsync(a)).InsertedCrafts, Is.EqualTo(1));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
        Assert.That(a.History.ReadAll(), Has.Count.EqualTo(3));
        await QuiesceAsync(a, b);

        // Only the new batch crosses the wire in either direction.
        a.Write(Craft("a", "3"));
        SyncSummary increment = await SyncOkAsync(a);
        Assert.That(increment.PublishedBatches, Is.EqualTo(1));
        Assert.That(_graph.Exists(Payload(increment, 2)), Is.True);
        int downloads = PayloadDownloads();
        SyncSummary received = await SyncOkAsync(b);
        Assert.That(received.ImportedBatches, Is.EqualTo(1));
        Assert.That(received.InsertedCrafts, Is.EqualTo(1));
        Assert.That(PayloadDownloads() - downloads, Is.EqualTo(1));

        // Relaying already present history creates no canonical revisions; afterwards replay moves nothing.
        long revisionA = a.Revision, revisionB = b.Revision;
        await QuiesceAsync(a, b);
        Assert.That((a.Revision, b.Revision), Is.EqualTo((revisionA, revisionB)));
        int objects = _graph.Paths().Count;
        foreach (Device device in new[] { a, b, a, b })
        {
            SyncSummary replay = await SyncOkAsync(device);
            Assert.That(replay.PublishedBatches + replay.ImportedBatches, Is.Zero);
        }
        Assert.That((a.Revision, b.Revision), Is.EqualTo((revisionA, revisionB)));
        Assert.That(_graph.Paths(), Has.Count.EqualTo(objects));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    [Test]
    public async Task PreparedIncrementResumesIntoExistingStreamAndThenIsANoOp()
    {
        Device device = NewDevice("resume");
        device.Write(Craft("a", "1"));
        SyncSummary first = await SyncOkAsync(device);
        device.Write(Craft("a", "2"));
        device.FaultPoint = (point, _) => point == "publish:after-outbox"
            ? throw new SimulatedCrashException(point) : Task.CompletedTask;
        Assert.ThrowsAsync<SimulatedCrashException>(() => SyncAsync(device));
        Assert.That(device.Status.Publications.Single().PublishedRevision, Is.EqualTo(first.PublishedRevision));
        Assert.That(device.Status.Publications.Single().HasPendingPublication, Is.True);
        string outbox = Directory.GetFiles(Path.Combine(device.StateDirectory, SyncStateStore.OutboxFolderName), "*.alhistory").Single();
        byte[] prepared = File.ReadAllBytes(outbox);

        device.FaultPoint = null;
        device.Restart();
        SyncSummary resumed = await SyncOkAsync(device);
        Assert.That(resumed.PendingPublications, Is.Zero);
        Assert.That(resumed.PublishedRevision, Is.EqualTo(device.Revision));
        Assert.That(_graph.File(Payload(resumed, 2)), Is.EqualTo(prepared));
        SyncSummary replay = await SyncOkAsync(device);
        Assert.That(replay.PublishedBatches + replay.ImportedBatches, Is.Zero);
        Assert.That(replay.PublishedRevision, Is.EqualTo(device.Revision));
    }

    // 28
    [Test]
    public async Task CompatibleEnrichmentPropagates()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        await SyncOkAsync(a);
        await SyncOkAsync(b);

        b.Write(Craft("a", "1") with { ConcentrationSpent = 3 });
        await SyncOkAsync(b);
        SyncSummary enriched = await SyncOkAsync(a);
        Assert.That(enriched.EnrichedCrafts, Is.EqualTo(1));
        Assert.That(a.History.ReadAll().Single().ConcentrationSpent, Is.EqualTo(3));
        await SyncOkAsync(b);
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // Large archives: a single archive substantially larger than the default batch target, uploaded in many
    // fragments and downloaded as a stream through the real engine.
    [Test]
    public async Task ArchivesLargerThanTheDefaultBatchTargetRoundTrip()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        RecipeDimension[] recipes = [.. Enumerable.Range(1, 400).Select(id =>
            new RecipeDimension(Retail, id, Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24 * 1024))))];
        Assert.That(a.History.WriteDimensions(CraftDimensions.Empty with { Recipes = recipes }).IsSuccessful);
        a.Options = b.Options = new SynchronizationOptions { TargetBatchBytes = 64L * 1024 * 1024 };

        SyncSummary published = await SyncOkAsync(a, new() { ChunkSize = 4 * OneDriveStorageOptions.ChunkAlignment });
        Assert.That(published.PublishedBatches, Is.EqualTo(1));
        long size = _graph.File(Payload(published, 1))!.LongLength;
        Assert.That(size, Is.GreaterThan(SynchronizationOptions.DefaultTargetBatchBytes));
        Assert.That(_graph.Requests.Count(request => request.Uri.Host == FakeGraph.UploadHost && request.Method == HttpMethod.Put),
            Is.GreaterThanOrEqualTo(size / (4 * OneDriveStorageOptions.ChunkAlignment)));

        Assert.That((await SyncOkAsync(b)).InsertedDimensions, Is.GreaterThanOrEqualTo(400));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 30
    [Test]
    public async Task OfflineInstallationsKeepRecordingAndRecover()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        await SyncOkAsync(a);

        _graph.Intercept = _ => throw new HttpRequestException("Simulated offline.");
        a.Write(Craft("a", "2"));
        SyncSummary offline = await SyncAsync(a);
        Assert.That(offline.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(offline.UnpublishedChanges, Is.GreaterThan(0));
        a.Write(Craft("a", "3"));

        StaticTokens expired = new() { Failure = new OneDriveException(OneDriveFailure.AuthenticationRequired, "Sign in again.") };
        _graph.Intercept = null;
        SyncSummary signedOut = await SyncAsync(a, expired);
        Assert.That(signedOut.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(signedOut.Error, Does.Contain("Sign in again"));

        SyncSummary online = await SyncOkAsync(a);
        Assert.That(online.UnpublishedChanges, Is.Zero);
        await SyncOkAsync(b);
        Assert.That(b.History.ReadAll(), Has.Count.EqualTo(3));
    }

    // 10 and 30: a deleted collection or unavailable root is never taken for a new, empty location.
    [Test]
    public async Task AMissingCollectionKeepsTheReinitializationSafeguard()
    {
        Device a = NewDevice("a");
        a.Write(Craft("a", "1"));
        await SyncOkAsync(a);

        _graph.RootStatus = System.Net.HttpStatusCode.Forbidden;
        Assert.That((await SyncAsync(a)).Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        _graph.RootStatus = null;

        _graph.Delete("sync");
        SyncSummary missing = await SyncAsync(a);
        Assert.That(missing.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(missing.Error, Does.Contain("namespace marker is missing"));
        Assert.That(_graph.Paths(), Is.Empty, "Nothing is recreated without an explicit reinitialization.");

        a.Options = new SynchronizationOptions { ReinitializeStorage = true };
        Assert.That((await SyncOkAsync(a)).PublishedBatches, Is.EqualTo(1));
    }

    [Test]
    public async Task AReplacedAppFolderNeverReceivesWritesOrAdvancesCheckpoints()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        await SyncOkAsync(a);

        // The alias is redirected during a run: the run stays on the folder it verified.
        a.Write(Craft("a", "2"));
        string? detached = null;
        _graph.Intercept = request =>
        {
            if (detached is null && request.RequestUri!.AbsolutePath.Contains("/drives/", StringComparison.Ordinal))
                detached = _graph.ReplaceAppFolder();
            return null;
        };
        Assert.That((await SyncOkAsync(a)).PublishedBatches, Is.EqualTo(1));
        _graph.Intercept = null;
        Assert.That(_graph.Paths(), Has.All.StartWith(detached!), "Nothing was written to the replacement folder.");

        // Later runs resolve the alias to the replacement and refuse it without reading, writing or advancing anything.
        a.Write(Craft("a", "3"));
        SyncSummary refused = await SyncAsync(a);
        Assert.That(refused.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(refused.UnpublishedChanges, Is.GreaterThan(0));
        SyncSummary other = await SyncAsync(b);
        Assert.That(other.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(other.Cursors, Is.Empty);
        Assert.That(b.History.ReadAll(), Is.Empty);
        Assert.That(_graph.Paths(), Has.All.StartWith(detached!));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AReplacedCollectionNeverReceivesWritesOrAdvancesCheckpoints(bool keepOriginal)
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        await SyncOkAsync(a);
        await SyncOkAsync(b);
        a.Write(Craft("a", "2"));
        await SyncOkAsync(a);
        string original = _graph.IdOf("sync");

        // During each device's next run, once its provider has pinned the collection, the collection is replaced by a
        // copy with identical child paths and content (including a's second batch, which b has not consumed yet).
        IReadOnlyDictionary<string, string>? replacement = null;
        void ReplaceOnFirstPinnedRequest() => _graph.Intercept = request =>
        {
            if (replacement is null && request.RequestUri!.AbsolutePath.Contains($"/items/{original}", StringComparison.Ordinal))
            {
                _graph.ReplaceCollection(keepOriginal: keepOriginal);
                replacement = _graph.Snapshot("sync");
            }
            return null;
        };

        string statusB = Checkpoints(b);
        ReplaceOnFirstPinnedRequest();
        SyncSummary consumer = await SyncAsync(b);
        if (!keepOriginal)
        {
            // The pinned collection is gone; the replacement's copy of a's batch is never consumed.
            Assert.That(consumer.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
            Assert.That(Checkpoints(b), Is.EqualTo(statusB), "No checkpoint advanced.");
        }
        Assert.That(_graph.Snapshot("sync"), Is.EquivalentTo(replacement!), "Nothing was written to the replacement.");

        _graph.Intercept = null;
        replacement = null;
        original = _graph.IdOf("sync");
        a.Write(Craft("a", "3"));
        string statusA = Checkpoints(a);
        ReplaceOnFirstPinnedRequest();
        SyncSummary publisher = await SyncAsync(a);
        Assert.That(publisher.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable), publisher.Error);
        Assert.That(publisher.UnpublishedChanges, Is.GreaterThan(0), "The publication checkpoint did not advance.");
        Assert.That(Checkpoints(a), Is.EqualTo(statusA));
        Assert.That(_graph.Snapshot("sync"), Is.EquivalentTo(replacement!), "Nothing was written to the replacement.");
        Assert.That(_graph.Paths(), Has.None.EndsWith("000000000003.alhistory"), "No new batch was published anywhere.");
    }

    private static string Checkpoints(Device device)
    {
        SyncStatus status = device.Status;
        return string.Join(";", status.Publications.Select(publication => $"{publication.Stream}:{publication.PublishedRevision}:{publication.PublishedBatches}")
            .Concat(status.Consumption.Select(cursor => $"{cursor.RemoteStream}:{cursor.LastSequence}:{cursor.LastThroughRevision}")));
    }

    [Test]
    public async Task AnAppFolderRemovedDuringARunIsUnavailableAndNotRecreated()
    {
        Device a = NewDevice("a");
        a.Write(Craft("a", "1"));
        await SyncOkAsync(a);

        a.Write(Craft("a", "2"));
        bool deleted = false;
        _graph.Intercept = request =>
        {
            if (!deleted && request.RequestUri!.AbsolutePath.Contains("/drives/", StringComparison.Ordinal))
            {
                deleted = true;
                _graph.DeleteAppFolder();
            }
            return null;
        };
        SyncSummary summary = await SyncAsync(a);
        Assert.That(summary.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(summary.Error, Does.Contain("app folder"));
        Assert.That(summary.UnpublishedChanges, Is.GreaterThan(0), "The publication checkpoint did not advance.");
        Assert.That(_graph.Paths(), Is.Empty);
    }

    // 31
    [Test]
    public async Task ACrashAfterRemotePublicationRecoversWithoutDuplicates()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"), Craft("a", "2"));
        a.FaultPoint = (point, _) => point == "publish:after-descriptor"
            ? throw new SimulatedCrashException(point) : Task.CompletedTask;
        Assert.ThrowsAsync<SimulatedCrashException>(() => SyncAsync(a));
        a.FaultPoint = null;
        a.Restart();

        // The final upload of the recovery also loses its response: the committed object is discovered, not replaced.
        _graph.LoseNextCommitResponse = true;
        a.Write(Craft("a", "3"));
        SyncSummary recovered = await SyncOkAsync(a);
        Assert.That(recovered.UnpublishedChanges, Is.Zero);
        Assert.That(_graph.Paths().Count(path => path.EndsWith(".alhistory", StringComparison.Ordinal)), Is.EqualTo(2));

        SyncSummary imported = await SyncOkAsync(b);
        Assert.That(imported.ImportedBatches, Is.EqualTo(2));
        Assert.That(b.History.ReadAll(), Has.Count.EqualTo(3));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 32
    [Test]
    public async Task CorruptedOrConflictingArchivesDoNotAdvanceConsumption()
    {
        Device a = NewDevice("a"), b = NewDevice("b"), c = NewDevice("c");
        a.Write(Craft("shared", "1", recipe: 7));
        SyncSummary published = await SyncOkAsync(a);
        string payload = Payload(published, 1);
        byte[] original = _graph.File(payload)!;
        byte[] corrupted = (byte[])original.Clone();
        corrupted[corrupted.Length / 2] ^= 0xFF;
        _graph.PutFile(payload, corrupted);

        SyncSummary rejected = await SyncAsync(b);
        Assert.That(rejected.Outcome, Is.EqualTo(SyncOutcome.CompletedWithIssues));
        Assert.That(rejected.Cursors, Is.Empty);
        Assert.That(b.History.ReadAll(), Is.Empty);

        _graph.PutFile(payload, original);
        Assert.That((await SyncOkAsync(b)).InsertedCrafts, Is.EqualTo(1));

        c.Write(Craft("shared", "1", recipe: 8));
        SyncSummary conflict = await SyncAsync(c);
        Assert.That(conflict.ConflictBatches, Is.GreaterThanOrEqualTo(1));
        Assert.That(conflict.Cursors, Is.Empty, "No conflicting stream advances its consumption checkpoint.");
        Assert.That(c.History.ReadAll().Single().RecipeId, Is.EqualTo(8));
    }

    [Test]
    public void DifferentAccountsDrivesOrRootsHaveDistinctLocations()
    {
        string[] locations =
        [
            Connection.LocationIdentity,
            (Connection with { AccountId = "other.9188040d-6c67-4c5b-b112-36a304b66dad" }).LocationIdentity,
            (Connection with { ClientId = "99999999-2222-3333-4444-555555555555" }).LocationIdentity,
            (Connection with { DriveId = "drive-2" }).LocationIdentity,
            (Connection with { AppFolderId = "approot-2" }).LocationIdentity,
            (Connection with { Collection = "other" }).LocationIdentity
        ];
        Assert.That(locations.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(locations.Length));
        Assert.That(Connection.LocationIdentity, Does.StartWith("onedrive:"));
        Assert.That((Connection with { Username = "renamed@example.test" }).LocationIdentity, Is.EqualTo(Connection.LocationIdentity),
            "A mutable display name never changes the binding.");
    }

    [Test]
    public async Task TheExistingDirectoryProviderStillSynchronizesAlongsideOneDrive()
    {
        Device a = NewDevice("a");
        a.Write(Craft("a", "1"));
        await SyncOkAsync(a);
        string directory = Path.Combine(_root, "shared");
        Directory.CreateDirectory(directory);
        SyncSummary local = await a.SyncOkAsync(new SharedDirectory(directory));
        Assert.That(local.PublishedBatches, Is.EqualTo(1));
        Assert.That(a.Status.Locations.Select(location => location.Location),
            Is.EquivalentTo(new[] { Connection.LocationIdentity, directory }));
        Assert.That(local.NamespaceId, Is.Not.EqualTo((await SyncOkAsync(a)).NamespaceId));
    }
}
