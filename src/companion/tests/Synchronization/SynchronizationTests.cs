using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

using ArtisanLogbook.History;
using ArtisanLogbook.HistoryStore;
using ArtisanLogbook.RemoteStorage;
using ArtisanLogbook.Synchronization;

using Dapper;

using DuckDB.NET.Data;

using NUnit.Framework;

using static Tests.Synchronization.Crafts;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace Tests.Synchronization;

[TestFixture]
public sealed class SynchronizationTests
{
    private readonly List<Device> _devices = [];
    private string _root = null!;
    private SharedDirectory _shared = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "artisan-sync-tests", Guid.NewGuid().ToString("N"));
        _shared = NewShared("shared");
    }

    [TearDown]
    public void TearDown()
    {
        foreach (Device device in _devices)
            device.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // 1
    [Test]
    public async Task InitialSynchronizationPublishesExistingHistoryForAnotherDevice()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"), Craft("a", "2"), Craft("a", "3"));
        Assert.That(a.History.WriteDimensions(CraftDimensions.Empty with { Recipes = [new(Retail, 7, "Recipe")] }).IsSuccessful);

        SyncSummary published = await a.SyncOkAsync(_shared);
        Assert.That(published.PublishedBatches, Is.EqualTo(1));
        Assert.That(published.PublishedChanges, Is.EqualTo(a.Revision));
        Assert.That(published.PublishedRevision, Is.EqualTo(a.Revision));
        Assert.That(published.UnpublishedChanges, Is.Zero);
        Assert.That(published.PendingPublications, Is.Zero);
        Assert.That(File.Exists(_shared.Descriptor(published.StreamId, 1)) && File.Exists(_shared.Payload(published.StreamId, 1)));

        SyncSummary imported = await b.SyncOkAsync(_shared);
        Assert.That(imported.NamespaceId, Is.EqualTo(published.NamespaceId));
        Assert.That(imported.ImportedBatches, Is.EqualTo(1));
        Assert.That(imported.InsertedCrafts, Is.EqualTo(3));
        Assert.That(imported.Cursors.Single(),
            Is.EqualTo(new SyncCursorSummary(published.StreamId, published.DeviceId, 1, a.Revision)));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 2
    [Test]
    public async Task IncrementalSynchronizationPublishesOnlyNewChangesAndTheirDependencies()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "old-1"), Craft("a", "old-2"));
        await a.SyncOkAsync(_shared);
        await b.SyncOkAsync(_shared);

        long before = a.Revision;
        CraftObservation[] added = Enumerable.Range(0, 5).Select(i => Craft("a", $"new-{i}") with
        {
            Reagents = [new(100 + i, 2, null)],
            Outputs = [new(200 + i, null, 1)]
        }).ToArray();
        a.Write(added);
        SyncSummary summary = await a.SyncOkAsync(_shared);

        Assert.That(summary.PublishedBatches, Is.EqualTo(1));
        Assert.That(summary.PublishedChanges, Is.EqualTo(a.Revision - before));
        CraftHistory batch = SharedDirectory.ReadPayload(_shared.Payload(summary.StreamId, 2));
        Assert.That(batch.Crafts.Select(c => c.Identity), Is.EquivalentTo(added.Select(c => c.Identity)));
        Assert.That(batch.Crafts, Is.EquivalentTo(added));

        SyncSummary imported = await b.SyncOkAsync(_shared);
        Assert.That(imported.InsertedCrafts, Is.EqualTo(5));
        Assert.That(imported.AlreadyPresentCrafts, Is.Zero);
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 3
    [Test]
    public async Task EnrichmentOnAnotherDeviceReachesTheOriginalDevice()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        await a.SyncOkAsync(_shared);
        await b.SyncOkAsync(_shared);

        b.Write(Craft("a", "1") with { ConcentrationSpent = 3, HasIngenuityProc = false });
        await b.SyncOkAsync(_shared);
        SyncSummary received = await a.SyncOkAsync(_shared);

        Assert.That(received.EnrichedCrafts, Is.EqualTo(1));
        CraftObservation craft = a.History.ReadAll().Single();
        Assert.That(craft.ConcentrationSpent, Is.EqualTo(3));
        Assert.That(craft.HasIngenuityProc, Is.False);
        Assert.That(craft.IngenuityRefund, Is.Null, "Unknown facts stay unknown.");
        await b.SyncOkAsync(_shared);
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 4
    [Test]
    public async Task DimensionOnlyChangesPropagateWithoutCrafts()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        await a.SyncOkAsync(_shared);
        await b.SyncOkAsync(_shared);

        Assert.That(a.History.WriteDimensions(CraftDimensions.Empty with
        {
            Recipes = [new(Retail, 7, "Named later", MaxQuality: 5)],
            Items = [new(Retail, 4242, "New item")]
        }).IsSuccessful);
        SyncSummary summary = await a.SyncOkAsync(_shared);
        Assert.That(summary.PublishedBatches, Is.EqualTo(1));
        CraftHistory batch = SharedDirectory.ReadPayload(_shared.Payload(summary.StreamId, 2));
        Assert.That(batch.Crafts, Is.Empty);

        await b.SyncOkAsync(_shared);
        CraftDimensions dimensions = b.History.ReadHistory().Dimensions;
        Assert.That(dimensions.Recipes.Single(r => r.Id == 7), Is.EqualTo(new RecipeDimension(Retail, 7, "Named later", MaxQuality: 5)));
        Assert.That(dimensions.Items, Does.Contain(new ItemDimension(Retail, 4242, "New item")));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 5
    [Test]
    public async Task IndependentlyDivergedDevicesConverge()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"), Craft("a", "2"));
        b.Write(Craft("b", "1"));

        await ConvergeAsync(_shared, a, b);

        Assert.That(a.History.ReadAll().Select(c => c.Identity), Is.EquivalentTo(new CraftIdentity[]
        {
            new("a", "1"), new("a", "2"), new("b", "1")
        }));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 6 and 7
    [Test]
    public async Task ThreeIndependentDevicesConvergeAndThenReplayIsANoOp()
    {
        Device a = NewDevice("a"), b = NewDevice("b"), c = NewDevice("c");
        a.Write(Craft("a", "1"), Craft("a", "2"));
        b.Write(Craft("b", "1"));
        c.Write(Craft("c", "1", Forever));
        await a.SyncOkAsync(_shared);
        await b.SyncOkAsync(_shared);

        // They keep evolving while only partly synchronized.
        b.Write(Craft("a", "1") with { ConcentrationSpent = 9 });
        c.Write(Craft("c", "2") with { MulticraftBonus = 2 });
        Assert.That(a.History.WriteDimensions(CraftDimensions.Empty with { Recipes = [new(Retail, 7, "Shared recipe")] }).IsSuccessful);
        await c.SyncOkAsync(_shared);
        a.Write(Craft("a", "3"));

        int rounds = await ConvergeAsync(_shared, a, b, c);
        TestContext.Out.WriteLine($"Three devices converged after {rounds} rounds.");

        byte[] expected = a.Canonical();
        Assert.That(b.Canonical(), Is.EqualTo(expected));
        Assert.That(c.Canonical(), Is.EqualTo(expected));
        IReadOnlyList<CraftObservation> crafts = c.History.ReadAll();
        Assert.That(crafts.Select(x => x.Identity), Is.Unique);
        Assert.That(crafts, Has.Count.EqualTo(6));
        Assert.That(crafts.Single(x => x.Identity == new CraftIdentity("a", "1")).ConcentrationSpent, Is.EqualTo(9));
        Assert.That(c.History.ReadHistory().Dimensions.Recipes.Single(r => r.Game == Retail && r.Id == 7).Name, Is.EqualTo("Shared recipe"));

        // Identical replay: nothing new is published or changed, repeatedly.
        long[] revisions = [a.Revision, b.Revision, c.Revision];
        for (int round = 0; round < 2; round++)
        {
            foreach (Device device in new[] { a, b, c })
            {
                SyncSummary summary = await device.SyncOkAsync(_shared);
                Assert.That(summary.PublishedBatches, Is.Zero);
                Assert.That(summary.ImportedBatches, Is.Zero);
                Assert.That(summary.ImportedCanonicalChanges, Is.Zero);
            }
        }
        Assert.That(new[] { a.Revision, b.Revision, c.Revision }, Is.EqualTo(revisions));
    }

    // 7: re-importing what is already present creates no revisions (no echo loop)
    [Test]
    public async Task ReimportingAlreadyPresentHistoryCreatesNoRevisions()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"), Craft("a", "2"));
        await a.SyncOkAsync(_shared);
        SyncSummary echo = await b.SyncOkAsync(_shared);
        Assert.That(echo.PublishedBatches, Is.EqualTo(1), "Remotely learned facts are republished once by each learner.");

        long revision = a.Revision;
        SyncSummary back = await a.SyncOkAsync(_shared);
        Assert.That(back.ImportedBatches, Is.EqualTo(1));
        Assert.That(back.AlreadyPresentCrafts, Is.EqualTo(2));
        Assert.That(back.ImportedCanonicalChanges, Is.Zero);
        Assert.That(back.PublishedBatches, Is.Zero);
        Assert.That(a.Revision, Is.EqualTo(revision));
    }

    // 8
    [Test]
    public async Task OfflineDeviceKeepsRecordingAndPublishesWhenStorageReturns()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        await a.SyncOkAsync(_shared);

        string away = _shared.Path + "-unmounted";
        Directory.Move(_shared.Path, away);
        a.Write(Craft("a", "2"), Craft("a", "3"));
        SyncSummary offline = await a.SyncAsync(_shared);
        Assert.That(offline.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(offline.Error, Is.Not.Null);
        Assert.That(offline.Failure, Is.EqualTo(new SyncFailure(SyncFailureKind.RootUnavailable)));
        Assert.That(offline.UnpublishedChanges, Is.GreaterThan(0));
        Assert.That(Directory.Exists(_shared.Path), Is.False, "An unavailable location is never recreated.");

        // An empty directory in place of a previously used one is treated as not mounted, not as a new namespace.
        Directory.CreateDirectory(_shared.Path);
        SyncSummary unmarked = await a.SyncAsync(_shared);
        Assert.That(unmarked.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(unmarked.Failure!.Kind, Is.EqualTo(SyncFailureKind.NamespaceUnavailable), "Never reinitialized automatically.");
        Directory.Delete(_shared.Path);

        Directory.Move(away, _shared.Path);
        SyncSummary online = await a.SyncOkAsync(_shared);
        Assert.That(online.PublishedBatches, Is.EqualTo(1));
        Assert.That(online.UnpublishedChanges, Is.Zero);
        await b.SyncOkAsync(_shared);
        Assert.That(b.History.ReadAll(), Has.Count.EqualTo(3));
    }

    [Test]
    public async Task UnavailableStorageDuringListingIsNotReportedAsSuccess()
    {
        Device a = NewDevice("a");
        a.Write(Craft("a", "1"));
        await a.SyncOkAsync(_shared);
        a.Write(Craft("a", "2"));
        _shared.Decorate = s => new FaultyStorage(s) { FailList = () => new StorageUnavailableException("Simulated outage.") };

        SyncSummary failed = await a.SyncAsync(_shared);
        Assert.That(failed.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(failed.Error, Does.Contain("Simulated outage"));
        Assert.That(failed.Failure!.Kind, Is.EqualTo(SyncFailureKind.Unavailable));
        Assert.That(a.Status.Publications.Single().LastError, Does.Contain("Simulated outage"));

        _shared.Decorate = null;
        Assert.That((await a.SyncOkAsync(_shared)).PublishedBatches, Is.EqualTo(1));
        Assert.That(a.Status.Publications.Single().LastError, Is.Null);
    }

    // 9
    [Test]
    public async Task InterruptedUploadNeverBecomesVisible()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"), Craft("a", "2"));
        _shared.Decorate = s => new FaultyStorage(s)
        {
            WrapPublishedContent = (key, content) => key.Name.EndsWith(".alhistory", StringComparison.Ordinal)
                ? new FailingAfterStream(content, 64) : content
        };

        SyncSummary interrupted = await a.SyncAsync(_shared);
        Assert.That(interrupted.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(interrupted.PendingPublications, Is.EqualTo(1));
        Assert.That(interrupted.PublishedRevision, Is.Zero);
        Assert.That(_shared.AllFiles().Select(Path.GetFileName), Is.EqualTo(new[] { "artisan-logbook-sync.json" }),
            "No partial or temporary file remains visible.");

        SyncSummary consumer = await b.SyncOkAsync(_shared);
        Assert.That(consumer.ImportedBatches, Is.Zero);

        _shared.Decorate = null;
        SyncSummary retried = await a.SyncOkAsync(_shared);
        Assert.That(retried.PublishedBatches, Is.EqualTo(1));
        Assert.That(retried.PendingPublications, Is.Zero);
        Assert.That((await b.SyncOkAsync(_shared)).InsertedCrafts, Is.EqualTo(2));
    }

    // 10, 16 and 19: crash or cancellation at each publication boundary, enrichment before retry, then restart
    [TestCase("publish:after-outbox", false)]
    [TestCase("publish:after-payload", false)]
    [TestCase("publish:after-descriptor", false)]
    [TestCase("publish:after-outbox", true)]
    [TestCase("publish:after-payload", true)]
    public async Task InterruptedPublicationRecoversTheExactPreparedBatch(string point, bool cancel)
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"), Craft("a", "2"));
        using CancellationTokenSource cancellation = new();
        a.FaultPoint = (reached, token) =>
        {
            if (reached != point) return Task.CompletedTask;
            if (!cancel) throw new SimulatedCrashException(point);
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        if (cancel)
            Assert.ThrowsAsync<OperationCanceledException>(() => a.SyncAsync(_shared, cancellation.Token));
        else
            Assert.ThrowsAsync<SimulatedCrashException>(() => a.SyncAsync(_shared));
        Guid device = a.Status.DeviceId!.Value;
        Assert.That(a.Status.Publications.Single().HasPendingPublication, Is.True);
        Assert.That(a.Status.Publications.Single().PublishedRevision, Is.Zero);

        // New local enrichment of a prepared craft must not alter the prepared immutable batch.
        a.Write(Craft("a", "1") with { ConcentrationSpent = 4 });
        a.FaultPoint = null;
        a.Restart();
        Assert.That(a.Status.DeviceId, Is.EqualTo(device));
        Assert.That(a.Status.Publications.Single().HasPendingPublication, Is.True);

        SyncSummary recovered = await a.SyncOkAsync(_shared);
        Assert.That(recovered.DeviceId, Is.EqualTo(device));
        Assert.That(recovered.PublishedBatches, Is.EqualTo(2));
        Assert.That(recovered.Warnings, Is.Empty);
        Assert.That(_shared.StreamFolders(), Has.Count.EqualTo(1));
        Assert.That(_shared.Descriptors(recovered.StreamId), Has.Count.EqualTo(2));
        CraftHistory first = SharedDirectory.ReadPayload(_shared.Payload(recovered.StreamId, 1));
        Assert.That(first.Crafts.Single(c => c.Identity.Observation == "1").ConcentrationSpent, Is.Null,
            "Batch 1 retains the bytes prepared before the enrichment.");
        CraftHistory second = SharedDirectory.ReadPayload(_shared.Payload(recovered.StreamId, 2));
        Assert.That(second.Crafts.Single().ConcentrationSpent, Is.EqualTo(4));
        string descriptor = File.ReadAllText(_shared.Descriptor(recovered.StreamId, 1));
        Assert.That(descriptor, Does.Contain(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(_shared.Payload(recovered.StreamId, 1))))));

        await b.SyncOkAsync(_shared);
        Assert.That(b.History.ReadAll().Single(c => c.Identity.Observation == "1").ConcentrationSpent, Is.EqualTo(4));
        Assert.That((await a.SyncOkAsync(_shared)).PublishedBatches, Is.Zero);
    }

    [Test]
    public async Task RestoringWhileBatchIsPendingDoesNotPublishRetiredOutbox()
    {
        Device a = NewDevice("a");
        a.Write(Craft("a", "1"));
        SyncSummary first = await a.SyncOkAsync(_shared);
        string backup = Path.Combine(_root, "pending-backup.duckdb");
        a.Stop();
        File.Copy(a.DatabasePath, backup);
        a.Start();

        a.Write(Craft("a", "2"));
        a.FaultPoint = (point, _) => point == "publish:after-outbox"
            ? throw new SimulatedCrashException(point) : Task.CompletedTask;
        Assert.ThrowsAsync<SimulatedCrashException>(() => a.SyncAsync(_shared));
        Assert.That(a.Status.Publications.Single(p => p.Active).HasPendingPublication, Is.True);

        a.Stop();
        File.Copy(backup, a.DatabasePath, overwrite: true);
        a.Start();
        a.FaultPoint = null;
        SyncSummary restored = await a.SyncOkAsync(_shared);

        Assert.That(restored.Warnings, Has.Some.Contains("restored or rolled back"));
        Assert.That(restored.StreamId, Is.Not.EqualTo(first.StreamId));
        Assert.That(restored.PendingPublications, Is.Zero);
        Assert.That(File.Exists(_shared.Descriptor(first.StreamId, 2)), Is.False,
            "The pending batch from the retired stream must never be made visible.");
        Assert.That(File.Exists(_shared.Payload(first.StreamId, 2)), Is.False,
            "The pending payload from the retired stream must never be uploaded.");
        Assert.That(SharedDirectory.ReadPayload(_shared.Payload(restored.StreamId, 1)).Crafts
            .Select(c => c.Identity.Observation), Is.EquivalentTo(new[] { "1" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingOutboxDoesNotAdvanceWhenDescriptorPayloadIsAbsentOrCorrupt(bool corruptPayload)
    {
        Device a = NewDevice("a");
        a.Write(Craft("a", "1"));
        a.FaultPoint = (point, _) => point == "publish:after-descriptor"
            ? throw new SimulatedCrashException(point) : Task.CompletedTask;
        Assert.ThrowsAsync<SimulatedCrashException>(() => a.SyncAsync(_shared));
        Guid stream = a.Status.Publications.Single().Stream;
        File.Delete(OutboxPayload(a));

        string remotePayload = _shared.Payload(stream, 1);
        if (corruptPayload)
        {
            byte[] bytes = File.ReadAllBytes(remotePayload);
            bytes[0] ^= 0xff;
            File.WriteAllBytes(remotePayload, bytes);
        }
        else
        {
            File.Delete(remotePayload);
        }

        a.FaultPoint = null;
        SyncSummary failed = await a.SyncAsync(_shared);
        Assert.That(failed.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(failed.Error, Does.Contain("descriptor exists remotely"));
        Assert.That(failed.PublishedRevision, Is.Zero);
        Assert.That(failed.PendingPublications, Is.EqualTo(1));
        Assert.That(File.Exists(_shared.Descriptor(stream, 1)), Is.True);
    }

    [Test]
    public async Task MissingPendingBatchDoesNotReuseASequenceAPeerMayHaveConsumed()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        SyncSummary first = await a.SyncOkAsync(_shared);
        a.Write(Craft("a", "2"));
        a.FaultPoint = (point, _) => point == "publish:after-descriptor"
            ? throw new SimulatedCrashException(point) : Task.CompletedTask;
        Assert.ThrowsAsync<SimulatedCrashException>(() => a.SyncAsync(_shared));
        SyncSummary consumed = await b.SyncOkAsync(_shared);
        Assert.That(consumed.Cursors.Single().LastSequence, Is.EqualTo(2));

        File.Delete(OutboxPayload(a));
        File.Delete(_shared.Descriptor(first.StreamId, 2));
        File.Delete(_shared.Payload(first.StreamId, 2));
        a.Write(Craft("a", "2") with { ConcentrationSpent = 5 });
        a.FaultPoint = null;
        SyncSummary recovered = await a.SyncOkAsync(_shared);

        Assert.That(recovered.StreamId, Is.Not.EqualTo(first.StreamId));
        Assert.That(recovered.DeviceId, Is.EqualTo(first.DeviceId));
        Assert.That(recovered.PendingPublications, Is.Zero);
        Assert.That(recovered.Warnings, Has.Some.Contains("sequence will not be reused"));
        Assert.That(File.Exists(_shared.Descriptor(first.StreamId, 2)), Is.False);
        Assert.That(File.Exists(_shared.Payload(first.StreamId, 2)), Is.False);
        await b.SyncOkAsync(_shared);
        Assert.That(b.History.ReadAll().Single(c => c.Identity.Observation == "2").ConcentrationSpent, Is.EqualTo(5));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InvalidLocalOutboxIsNotUploadedAndCanBeRetried(bool truncate)
    {
        Device a = NewDevice("a");
        a.Write(Craft("a", "1"));
        a.FaultPoint = (point, _) => point == "publish:after-outbox"
            ? throw new SimulatedCrashException(point) : Task.CompletedTask;
        Assert.ThrowsAsync<SimulatedCrashException>(() => a.SyncAsync(_shared));
        string outbox = OutboxPayload(a);
        byte[] expected = File.ReadAllBytes(outbox);
        byte[] invalid = truncate ? expected[..^1] : (byte[])expected.Clone();
        invalid[0] ^= 0xff;
        File.WriteAllBytes(outbox, invalid);

        a.FaultPoint = null;
        SyncSummary failed = await a.SyncAsync(_shared);
        Assert.That(failed.Outcome, Is.EqualTo(SyncOutcome.StorageUnavailable));
        Assert.That(failed.Error, Does.Contain("outbox payload").And.Contain("integrity verification"));
        Assert.That(failed.PublishedRevision, Is.Zero);
        Assert.That(failed.PendingPublications, Is.EqualTo(1));
        Assert.That(_shared.AllFiles().Select(Path.GetFileName), Is.EqualTo(new[] { SyncProtocol.MarkerName }));

        File.WriteAllBytes(outbox, expected);
        SyncSummary recovered = await a.SyncOkAsync(_shared);
        Assert.That(recovered.StreamId, Is.EqualTo(failed.StreamId));
        Assert.That(recovered.PendingPublications, Is.Zero);
        Assert.That(File.ReadAllBytes(_shared.Payload(recovered.StreamId, 1)), Is.EqualTo(expected));
    }

    // 11 and 16: crash or cancellation after a committed import but before the cursor advanced
    [TestCase(false)]
    [TestCase(true)]
    public async Task ReplayOfAnImportedButUncheckpointedBatchIsSafe(bool cancel)
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"), Craft("a", "2"));
        await a.SyncOkAsync(_shared);
        using CancellationTokenSource cancellation = new();
        b.FaultPoint = (point, token) =>
        {
            if (point != "consume:after-import") return Task.CompletedTask;
            if (!cancel) throw new SimulatedCrashException(point);
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        if (cancel)
            Assert.ThrowsAsync<OperationCanceledException>(() => b.SyncAsync(_shared, cancellation.Token));
        else
            Assert.ThrowsAsync<SimulatedCrashException>(() => b.SyncAsync(_shared));
        Assert.That(b.History.ReadAll(), Has.Count.EqualTo(2), "The import committed.");
        Assert.That(b.Status.Consumption, Is.Empty, "The batch was not marked consumed.");
        long revision = b.Revision;

        b.FaultPoint = null;
        b.Restart();
        SyncSummary replay = await b.SyncOkAsync(_shared);
        Assert.That(replay.ImportedBatches, Is.EqualTo(1));
        Assert.That(replay.AlreadyPresentCrafts, Is.EqualTo(2));
        Assert.That(replay.ImportedCanonicalChanges, Is.Zero);
        Assert.That(b.Revision, Is.EqualTo(revision));
        Assert.That(replay.Cursors.Single().LastSequence, Is.EqualTo(1));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 12
    [Test]
    public async Task LateConflictRejectsTheWholeBatchAndKeepsItsCursor()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"), Craft("a", "2"), Craft("a", "3"));
        await a.SyncOkAsync(_shared);
        b.Write(Craft("a", "3", recipe: 999));

        SyncSummary conflicted = await b.SyncAsync(_shared);
        Assert.That(conflicted.Outcome, Is.EqualTo(SyncOutcome.CompletedWithIssues));
        Assert.That(conflicted.ConflictBatches, Is.EqualTo(1));
        Assert.That(conflicted.ImportedBatches, Is.Zero);
        Assert.That(conflicted.Cursors, Is.Empty);
        SyncIssue issue = conflicted.Issues.Single();
        Assert.That(issue.Kind, Is.EqualTo(SyncIssueKinds.Conflict));
        Assert.That(issue.Sequence, Is.EqualTo(1));
        Assert.That(issue.Message, Does.Contain("a/3").And.Contain(a.Status.DeviceId!.Value.ToString()));
        Assert.That(b.History.ReadAll().Select(c => c.Identity.Observation), Is.EqualTo(new[] { "3" }),
            "Earlier crafts of the conflicting batch were rolled back.");

        SyncSummary retried = await b.SyncAsync(_shared);
        Assert.That(retried.Issues.Single().Attempts, Is.EqualTo(2));
        Assert.That(b.History.ReadAll().Single().RecipeId, Is.EqualTo(999), "Local facts are never overwritten.");
        Assert.That(b.Status.Issues.Single().Issue.Kind, Is.EqualTo(SyncIssueKinds.Conflict));
    }

    // 13
    [Test]
    public async Task CorruptedArchiveIsRejectedWithoutTouchingHistoryAndRetriedAfterRepair()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        SyncSummary published = await a.SyncOkAsync(_shared);
        string payload = _shared.Payload(published.StreamId, 1);
        byte[] original = File.ReadAllBytes(payload);
        byte[] corrupted = (byte[])original.Clone();
        corrupted[corrupted.Length / 2] ^= 0xFF;
        File.WriteAllBytes(payload, corrupted);
        b.Write(Craft("b", "1"));
        byte[] before = b.Canonical();
        long revision = b.Revision;

        SyncSummary rejected = await b.SyncAsync(_shared);
        Assert.That(rejected.Outcome, Is.EqualTo(SyncOutcome.CompletedWithIssues));
        Assert.That(rejected.RejectedBatches, Is.EqualTo(1));
        Assert.That(rejected.Issues.Single().Kind, Is.EqualTo(SyncIssueKinds.Invalid));
        Assert.That(b.Canonical(), Is.EqualTo(before));
        Assert.That(b.Revision, Is.EqualTo(revision));

        File.WriteAllBytes(payload, original);
        SyncSummary repaired = await b.SyncOkAsync(_shared);
        Assert.That(repaired.InsertedCrafts, Is.EqualTo(1));
        Assert.That(repaired.Issues, Is.Empty);
    }

    // 14
    [Test]
    public async Task MissingRemoteBatchIsDetectedAndNotSkipped()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        SyncSummary published = null!;
        foreach (string id in new[] { "1", "2", "3" })
        {
            a.Write(Craft("a", id));
            published = await a.SyncOkAsync(_shared);
        }
        string hidden = Path.Combine(_root, "hidden");
        Directory.CreateDirectory(hidden);
        File.Move(_shared.Descriptor(published.StreamId, 2), Path.Combine(hidden, "d"));
        File.Move(_shared.Payload(published.StreamId, 2), Path.Combine(hidden, "p"));

        SyncSummary gap = await b.SyncAsync(_shared);
        Assert.That(gap.Outcome, Is.EqualTo(SyncOutcome.CompletedWithIssues));
        Assert.That(gap.Gaps, Is.EqualTo(1));
        Assert.That(gap.ImportedBatches, Is.EqualTo(1));
        Assert.That(gap.Cursors.Single().LastSequence, Is.EqualTo(1));
        Assert.That(gap.Issues.Single(), Has.Property(nameof(SyncIssue.Kind)).EqualTo(SyncIssueKinds.Gap)
            .And.Property(nameof(SyncIssue.Sequence)).EqualTo(2));
        Assert.That(b.History.ReadAll().Select(c => c.Identity.Observation), Is.EqualTo(new[] { "1" }));

        File.Move(Path.Combine(hidden, "d"), _shared.Descriptor(published.StreamId, 2));
        File.Move(Path.Combine(hidden, "p"), _shared.Payload(published.StreamId, 2));
        SyncSummary resumed = await b.SyncOkAsync(_shared);
        Assert.That(resumed.ImportedBatches, Is.EqualTo(2));
        Assert.That(b.History.ReadAll(), Has.Count.EqualTo(3));
    }

    [Test]
    public async Task DescriptorWithoutPayloadWaitsWithoutAdvancing()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        SyncSummary published = await a.SyncOkAsync(_shared);
        string payload = _shared.Payload(published.StreamId, 1);
        string hidden = Path.Combine(_root, "payload");
        File.Move(payload, hidden);

        SyncSummary waiting = await b.SyncAsync(_shared);
        Assert.That(waiting.IncompleteRemoteBatches, Is.EqualTo(1));
        Assert.That(waiting.Cursors, Is.Empty);
        File.Move(hidden, payload);
        Assert.That((await b.SyncOkAsync(_shared)).InsertedCrafts, Is.EqualTo(1));
    }

    // 15
    [Test]
    public async Task ConcurrentPublishersNeverOverwriteEachOther()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write([.. Enumerable.Range(0, 40).Select(i => Craft("a", i.ToString()))]);
        b.Write([.. Enumerable.Range(0, 40).Select(i => Craft("b", i.ToString()))]);
        a.Options = b.Options = new SynchronizationOptions { MaxChangesPerBatch = 10 };

        SyncSummary[] results = await Task.WhenAll(Task.Run(() => a.SyncAsync(_shared)), Task.Run(() => b.SyncAsync(_shared)));
        Assert.That(results.Select(r => r.Outcome), Is.All.EqualTo(SyncOutcome.Completed));
        Assert.That(results[0].NamespaceId, Is.EqualTo(results[1].NamespaceId), "Both read the single winning marker.");
        Assert.That(_shared.StreamFolders(), Has.Count.EqualTo(2));
        foreach (SyncSummary result in results)
            Assert.That(_shared.Descriptors(result.StreamId), Has.Count.EqualTo(result.PublishedBatches));

        await ConvergeAsync(_shared, a, b);
        Assert.That(a.History.ReadAll(), Has.Count.EqualTo(80));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    [Test]
    public async Task OverlappingSynchronizationOfOneInstallationIsRejected()
    {
        Device a = NewDevice("a");
        a.Write(Craft("a", "1"));
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        a.FaultPoint = async (point, _) =>
        {
            if (point != "publish:before-page") return;
            reached.TrySetResult();
            await release.Task;
        };
        Task<SyncSummary> first = Task.Run(() => a.SyncAsync(_shared));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        a.FaultPoint = null;

        Assert.ThrowsAsync<SynchronizationBusyException>(() => a.SyncAsync(_shared));
        release.SetResult();
        Assert.That((await first).Outcome, Is.EqualTo(SyncOutcome.Completed));
        Assert.That((await a.SyncOkAsync(_shared)).PublishedBatches, Is.Zero);
    }

    // 16: cancellation while bytes are being copied
    [Test]
    public async Task CancellationDuringCopyLeavesNoPartialBatchAndKeepsPendingWork()
    {
        Device a = NewDevice("a");
        a.Write(Craft("a", "1"));
        using CancellationTokenSource cancellation = new();
        _shared.Decorate = s => new FaultyStorage(s)
        {
            WrapPublishedContent = (key, content) =>
            {
                if (key.Name.EndsWith(".alhistory", StringComparison.Ordinal))
                    cancellation.Cancel();
                return content;
            }
        };
        Assert.That(async () => await a.SyncAsync(_shared, cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(_shared.AllFiles().Select(Path.GetFileName), Is.EqualTo(new[] { "artisan-logbook-sync.json" }));
        Assert.That(a.Status.Publications.Single().HasPendingPublication, Is.True);

        _shared.Decorate = null;
        Assert.That((await a.SyncOkAsync(_shared)).PublishedBatches, Is.EqualTo(1));
    }

    // 17: replacement by a new database
    [Test]
    public async Task ReplacementDatabaseStartsANewStreamAndRecoversSharedHistory()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"), Craft("a", "2"));
        SyncSummary original = await a.SyncOkAsync(_shared);
        await b.SyncOkAsync(_shared);

        a.Stop();
        Assert.That(Store.Erase(a.DatabasePath), Is.True);
        a.Start();
        a.Write(Craft("a", "3"));
        SyncSummary replaced = await a.SyncOkAsync(_shared);
        Assert.That(replaced.DatabaseId, Is.Not.EqualTo(original.DatabaseId));
        Assert.That(replaced.StreamId, Is.Not.EqualTo(original.StreamId));
        Assert.That(replaced.DeviceId, Is.EqualTo(original.DeviceId));
        Assert.That(replaced.ImportedBatches, Is.GreaterThan(0), "The new database consumes every stream from the beginning.");
        Assert.That(replaced.PublishedRevision, Is.EqualTo(a.Revision), "It publishes its own history from revision zero.");
        Assert.That(SharedDirectory.ReadPayload(_shared.Payload(replaced.StreamId, 1)).Crafts.Select(c => c.Identity.Observation),
            Does.Contain("3"));

        await ConvergeAsync(_shared, a, b);
        Assert.That(b.History.ReadAll(), Has.Count.EqualTo(3));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 17: restore of an older copy of the same database
    [Test]
    public async Task RestoredDatabaseDoesNotReuseItsNewerPublicationCheckpoint()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        await a.SyncOkAsync(_shared);
        string backup = Path.Combine(_root, "backup.duckdb");
        a.Stop();
        File.Copy(a.DatabasePath, backup);
        a.Start();
        a.Write(Craft("a", "2"), Craft("a", "3"));
        SyncSummary newer = await a.SyncOkAsync(_shared);
        await b.SyncOkAsync(_shared);

        a.Stop();
        File.Copy(backup, a.DatabasePath, overwrite: true);
        a.Start();
        Assert.That(a.History.GetDatabaseId(), Is.EqualTo(newer.DatabaseId), "A restored copy keeps its database identity.");
        a.Write(Craft("a", "4"));
        SyncSummary restored = await a.SyncOkAsync(_shared);
        Assert.That(restored.Warnings, Has.Some.Contains("restored or rolled back"));
        Assert.That(restored.StreamId, Is.Not.EqualTo(newer.StreamId));
        Assert.That(a.History.ReadAll().Select(c => c.Identity.Observation), Is.EquivalentTo(new[] { "1", "2", "3", "4" }),
            "Facts published before the restore are recovered from the shared history.");
        Assert.That(a.Status.Publications.Count(p => !p.Active), Is.EqualTo(1));

        await ConvergeAsync(_shared, a, b);
        Assert.That(b.History.ReadAll(), Has.Count.EqualTo(4));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 17: a restore that reaches the published revision again with an identical journal entry but different facts
    [Test]
    public async Task RestoreThatReproducesThePublishedJournalIsStillDetected()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        string backup = Path.Combine(_root, "backup.duckdb");
        a.Stop();
        File.Copy(a.DatabasePath, backup);
        a.Start();
        a.Write(Craft("a", "2"));
        SyncSummary published = await a.SyncOkAsync(_shared);
        IReadOnlyList<HistoryChange> journal = a.History.ReadChangesSince(0).Changes;
        await b.SyncOkAsync(_shared);

        a.Stop();
        File.Copy(backup, a.DatabasePath, overwrite: true);
        a.Start();
        a.Write(Craft("a", "2") with { ConcentrationSpent = 5 });
        Assert.That(a.Revision, Is.EqualTo(published.PublishedRevision));
        Assert.That(a.History.ReadChangesSince(0).Changes, Is.EqualTo(journal),
            "Revision numbers and journal entries match what was published, but the craft holds an unpublished fact.");

        SyncSummary restored = await a.SyncOkAsync(_shared);
        Assert.That(restored.Warnings, Has.Some.Contains("restored or rolled back"));
        Assert.That(restored.StreamId, Is.Not.EqualTo(published.StreamId));
        Assert.That(restored.PublishedRevision, Is.EqualTo(a.Revision), "The restored history is published from revision zero.");

        await ConvergeAsync(_shared, a, b);
        Assert.That(b.History.ReadAll().Single(c => c.Identity.Observation == "2").ConcentrationSpent, Is.EqualTo(5));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 17: a restore that drops imported history while the publication checkpoint still matches the journal
    [Test]
    public async Task RestoreAfterAnUnpublishedImportReplaysTheImportedBatches()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        SyncSummary published = await a.SyncOkAsync(_shared);
        string backup = Path.Combine(_root, "backup.duckdb");
        a.Stop();
        File.Copy(a.DatabasePath, backup);
        a.Start();
        b.Write(Craft("b", "1"));
        await b.SyncOkAsync(_shared);

        // A imports B's batch and stops before publishing what it learned.
        a.FaultPoint = (point, _) => point == "publish:before-page" ? throw new SimulatedCrashException(point) : Task.CompletedTask;
        Assert.ThrowsAsync<SimulatedCrashException>(() => a.SyncAsync(_shared));
        Assert.That(a.Status.Consumption, Has.Count.EqualTo(1));
        Assert.That(a.Status.Publications.Single().PublishedRevision, Is.EqualTo(published.PublishedRevision));
        a.FaultPoint = null;

        a.Stop();
        File.Copy(backup, a.DatabasePath, overwrite: true);
        a.Start();
        Assert.That(a.Revision, Is.EqualTo(published.PublishedRevision), "The restored copy still holds the published revision.");
        SyncSummary restored = await a.SyncOkAsync(_shared);
        Assert.That(restored.Warnings, Has.Some.Contains("restored or rolled back"));
        Assert.That(restored.InsertedCrafts, Is.EqualTo(1), "B's batch is replayed instead of being treated as consumed.");
        Assert.That(a.History.ReadAll().Select(c => c.Identity.Origin), Is.EquivalentTo(new[] { "a", "b" }));

        await ConvergeAsync(_shared, a, b);
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // Cloned installation together with its synchronization state
    [TestCase(false)]
    [TestCase(true)]
    public async Task ClonedInstallationForksToANewDeviceIdentityWithoutOverwriting(bool cloneHasNewCraft)
    {
        Device a = NewDevice("a");
        a.Write(Craft("a", "1"));
        SyncSummary first = await a.SyncOkAsync(_shared);
        a.Stop();
        Device clone = CopyDevice(a, "clone");
        a.Start();

        a.Write(Craft("a", "original"));
        if (cloneHasNewCraft)
            clone.Write(Craft("a", "cloned"));
        SyncSummary original = await a.SyncOkAsync(_shared);
        byte[] published = File.ReadAllBytes(_shared.Payload(original.StreamId, 2));

        SyncSummary forked = await clone.SyncOkAsync(_shared);
        Assert.That(forked.Warnings, Has.Some.Contains("cloned synchronization state"));
        Assert.That(forked.DeviceId, Is.Not.EqualTo(first.DeviceId));
        Assert.That(forked.StreamId, Is.Not.EqualTo(first.StreamId));
        Assert.That(forked.InsertedCrafts, Is.EqualTo(1), "The fork reads the original stream in the same cycle.");
        Assert.That(File.ReadAllBytes(_shared.Payload(original.StreamId, 2)), Is.EqualTo(published), "Nothing was overwritten.");

        await ConvergeAsync(_shared, a, clone);
        string[] observations = cloneHasNewCraft ? ["1", "original", "cloned"] : ["1", "original"];
        Assert.That(a.History.ReadAll().Select(c => c.Identity.Observation), Is.EquivalentTo(observations));
        Assert.That(clone.Canonical(), Is.EqualTo(a.Canonical()));
    }

    [Test]
    public async Task CloneWithMatchingPendingBatchForksWhenOriginalAdvancesAndStartsNewStreamsEverywhere()
    {
        SharedDirectory second = NewShared("second");
        Device a = NewDevice("a"), peer = NewDevice("peer");
        a.Write(Craft("a", "1"));
        SyncSummary otherStream = await a.SyncOkAsync(second);
        await peer.SyncOkAsync(second);
        a.FaultPoint = (point, _) => point == "publish:after-descriptor"
            ? throw new SimulatedCrashException(point) : Task.CompletedTask;
        Assert.ThrowsAsync<SimulatedCrashException>(() => a.SyncAsync(_shared));
        a.FaultPoint = null;
        a.Stop();
        Device clone = CopyDevice(a, "clone");
        a.Start();

        a.Write(Craft("a", "2"));
        SyncSummary original = await a.SyncOkAsync(_shared);
        Assert.That(original.DeviceId, Is.EqualTo(otherStream.DeviceId), "The original can complete its own pending batch.");
        Assert.That(original.PublishedBatches, Is.EqualTo(2), "The original then publishes through the next sequence.");
        SyncSummary forked = await clone.SyncOkAsync(_shared);
        Assert.That(forked.DeviceId, Is.Not.EqualTo(original.DeviceId));
        Assert.That(forked.ImportedBatches, Is.EqualTo(2));
        Assert.That(clone.Status.Publications.Single(p => p.Stream == otherStream.StreamId).Active, Is.False);

        SyncSummary elsewhere = await clone.SyncOkAsync(second);
        Assert.That(elsewhere.DeviceId, Is.EqualTo(forked.DeviceId));
        Assert.That(elsewhere.StreamId, Is.Not.EqualTo(otherStream.StreamId));
        Assert.That(_shared.Descriptors(original.StreamId), Has.Count.EqualTo(2));
        Assert.That(second.Descriptors(otherStream.StreamId), Has.Count.EqualTo(1), "The old publisher identity is not reused.");
        Assert.That((await peer.SyncOkAsync(second)).InsertedCrafts, Is.EqualTo(1));
        Assert.That(peer.Canonical(), Is.EqualTo(clone.Canonical()));
    }

    // 18
    [Test]
    public async Task MigratedVersionTwoHistoryParticipatesFromRevisionZero()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "legacy-1"), Craft("a", "legacy-2", Forever));
        a.Stop();
        using (DuckDBConnection connection = new($"Data Source={a.DatabasePath}"))
        {
            connection.Open();
            connection.Execute("""
                DROP TABLE HistoryChange;
                DROP TABLE HistoryRevision;
                DROP TABLE HistoryDatabase;
                DROP TABLE HistoryRevisionMark;
                UPDATE __HistoryStoreMigration SET Version = 2
                """);
        }
        a.Start();
        Assert.That(a.Revision, Is.GreaterThan(0));

        SyncSummary baseline = await a.SyncOkAsync(_shared);
        Assert.That(baseline.PublishedChanges, Is.EqualTo(a.Revision));
        await b.SyncOkAsync(_shared);
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 19
    [Test]
    public async Task IdentitiesAndCheckpointsSurviveRestart()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        SyncSummary first = await a.SyncOkAsync(_shared);
        SyncSummary consumed = await b.SyncOkAsync(_shared);
        a.Restart();
        b.Restart();

        Assert.That(a.Status.DeviceId, Is.EqualTo(first.DeviceId));
        Assert.That(a.Status.Publications.Single(), Has.Property(nameof(SyncPublicationStatus.PublishedRevision)).EqualTo(first.PublishedRevision)
            .And.Property(nameof(SyncPublicationStatus.Stream)).EqualTo(first.StreamId));
        Assert.That(b.Status.Consumption.Single().LastSequence, Is.EqualTo(1));
        Assert.That(b.Status.Locations.Single().Namespace, Is.EqualTo(consumed.NamespaceId));

        SyncSummary again = await b.SyncOkAsync(_shared);
        Assert.That(again.DeviceId, Is.EqualTo(consumed.DeviceId));
        Assert.That(again.StreamId, Is.EqualTo(consumed.StreamId));
        Assert.That(again.ImportedBatches, Is.Zero);
        Assert.That(again.PublishedBatches, Is.Zero);
    }

    // 20
    [Test]
    public async Task GameContextsWithOverlappingIdsRemainSeparate()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "retail", Retail) with { Reagents = [new(100, 1, null)] },
            Craft("a", "forever", Forever) with { Reagents = [new(100, 3, null)] });
        Assert.That(a.History.WriteDimensions(CraftDimensions.Empty with
        {
            Recipes = [new(Retail, 7, "Retail recipe"), new(Forever, 7, "Forever recipe")],
            Items = [new(Retail, 100, "Retail item"), new(Forever, 100, "Forever item")]
        }).IsSuccessful);

        await ConvergeAsync(_shared, a, b);

        CraftHistory history = b.History.ReadHistory();
        Assert.That(history.Dimensions.Recipes.Where(r => r.Id == 7), Is.EquivalentTo(new[]
        {
            new RecipeDimension(Retail, 7, "Retail recipe"), new RecipeDimension(Forever, 7, "Forever recipe")
        }));
        Assert.That(history.Dimensions.Items.Where(i => i.Id == 100).Select(i => (i.Game, i.Name)), Is.EquivalentTo(new[]
        {
            (Retail, (string?)"Retail item"), (Forever, (string?)"Forever item")
        }));
        Assert.That(history.Crafts.Single(c => c.Game == Forever).Reagents!.Single().AllocatedQuantity, Is.EqualTo(3));
        Assert.That(b.History.ReadStatus().Contexts.Select(c => c.CraftCount), Is.EqualTo(new[] { 1L, 1L }));
    }

    // 21
    [Test]
    public async Task RecordLargerThanTheTargetBatchIsPublishedOnItsOwn()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        CraftObservation large = Craft("a", "large") with
        {
            Reagents = [.. Enumerable.Range(1, 1000).Select(i => new CraftReagent(i, i, null))]
        };
        a.Write(Craft("a", "small-1"), large, Craft("a", "small-2"));
        a.Options = new SynchronizationOptions { TargetBatchBytes = 8192 };

        SyncSummary summary = await a.SyncOkAsync(_shared);
        Assert.That(summary.PublishedChanges, Is.EqualTo(a.Revision), "No revision was skipped.");
        Assert.That(summary.PublishedBatches, Is.GreaterThan(1));
        TestContext.Out.WriteLine($"{summary.PublishedBatches} batches, {summary.OversizedBatches} oversized, {summary.PublishedChanges} changes.");
        Assert.That(summary.OversizedBatches, Is.EqualTo(1), "Only the indivisible large record exceeds the target.");
        long largest = _shared.Payloads(summary.StreamId).Max(p => new FileInfo(p).Length);
        TestContext.Out.WriteLine($"Largest payload {largest} bytes.");
        Assert.That(largest, Is.GreaterThan(8192));

        await b.SyncOkAsync(_shared);
        Assert.That(b.History.ReadAll().Single(c => c.Identity.Observation == "large"), Is.EqualTo(large));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // Several thousand observations across many bounded batches, followed by a small incremental run
    [Test]
    public async Task SeveralThousandObservationsSynchronizeInBoundedBatches()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        const int count = 3000;
        CraftObservation[] crafts = [.. Enumerable.Range(0, count).Select(i => Craft("a", $"bulk-{i}", i % 2 == 0 ? Retail : Forever, 100 + i % 50) with
        {
            ConcentrationSpent = i % 3 == 0 ? null : i % 7,
            Reagents = [new(1000 + i % 200, 2, null), new(2000 + i % 30, 1, 0.5m)],
            Outputs = [new(3000 + i % 50, i % 4 == 0 ? null : 2, 1)]
        })];
        Stopwatch setup = Stopwatch.StartNew();
        Assert.That(a.History.WriteBatch(new(crafts, CraftDimensions.Empty)).IsSuccessful);
        TestContext.Out.WriteLine($"Local C03 write of {count} crafts: {setup.ElapsedMilliseconds} ms.");
        a.Options = new SynchronizationOptions { TargetBatchBytes = 128 * 1024 };

        Stopwatch publish = Stopwatch.StartNew();
        SyncSummary published = await a.SyncOkAsync(_shared);
        publish.Stop();
        Stopwatch import = Stopwatch.StartNew();
        SyncSummary imported = await b.SyncOkAsync(_shared);
        import.Stop();
        long bytes = _shared.Payloads(published.StreamId).Sum(p => new FileInfo(p).Length);
        TestContext.Out.WriteLine($"{count} crafts, {published.PublishedChanges} changes: {published.PublishedBatches} batches, " +
            $"{bytes / 1024} KiB, published in {publish.ElapsedMilliseconds} ms, imported in {import.ElapsedMilliseconds} ms.");

        Assert.That(published.PublishedBatches, Is.GreaterThan(1));
        Assert.That(published.PublishedChanges, Is.EqualTo(a.Revision));
        Assert.That(_shared.Payloads(published.StreamId).Max(p => new FileInfo(p).Length), Is.LessThanOrEqualTo(128 * 1024));
        Assert.That(imported.InsertedCrafts, Is.EqualTo(count));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));

        Stopwatch echo = Stopwatch.StartNew();
        SyncSummary replay = await a.SyncOkAsync(_shared);
        TestContext.Out.WriteLine($"Origin replay of B's republished batches: {replay.ImportedBatches} batches, " +
            $"{replay.AlreadyPresentCrafts} already present, {echo.ElapsedMilliseconds} ms.");
        Assert.That(replay.InsertedCrafts + replay.EnrichedCrafts, Is.Zero);
        a.Write(Craft("a", "after-1"), Craft("a", "after-2"));
        SyncSummary incremental = await a.SyncOkAsync(_shared);
        Assert.That(incremental.PublishedBatches, Is.EqualTo(1));
        CraftHistory batch = SharedDirectory.ReadPayload(_shared.Payload(incremental.StreamId, published.PublishedBatches + 1));
        Assert.That(batch.Crafts, Has.Count.EqualTo(2), "Subsequent runs publish only new changes.");
    }

    // 22
    [Test]
    public async Task ChangeCommittedDuringPublicationIsPublishedByTheNextCycle()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        bool written = false;
        a.FaultPoint = (point, _) =>
        {
            if (point == "publish:before-page" && !written)
            {
                written = true;
                a.Write(Craft("a", "1") with { ConcentrationSpent = 5 }, Craft("a", "2"));
            }
            return Task.CompletedTask;
        };
        SyncSummary first = await a.SyncOkAsync(_shared);
        Assert.That(written, Is.True);
        Assert.That(first.UnpublishedChanges, Is.GreaterThan(0), "Changes after the fixed window wait for the next cycle.");

        a.FaultPoint = null;
        SyncSummary second = await a.SyncOkAsync(_shared);
        Assert.That(second.PublishedBatches, Is.EqualTo(1));
        Assert.That(second.UnpublishedChanges, Is.Zero);
        await b.SyncOkAsync(_shared);
        Assert.That(b.History.ReadAll().Single(c => c.Identity.Observation == "1").ConcentrationSpent, Is.EqualTo(5));
        Assert.That(b.Canonical(), Is.EqualTo(a.Canonical()));
    }

    // 23
    [Test]
    public async Task FactsPropagateThroughAnIntermediateDevice()
    {
        SharedDirectory left = _shared, right = NewShared("right");
        Device a = NewDevice("a"), b = NewDevice("b"), c = NewDevice("c");
        a.Write(Craft("a", "1"));
        await a.SyncOkAsync(left);
        await b.SyncOkAsync(left);
        await b.SyncOkAsync(right);
        SyncSummary reached = await c.SyncOkAsync(right);
        Assert.That(reached.InsertedCrafts, Is.EqualTo(1));
        Assert.That(reached.Cursors.Single().RemoteDevice, Is.Not.EqualTo(a.Status.DeviceId), "C never read A's batches.");

        c.Write(Craft("a", "1") with { MulticraftBonus = 6 });
        await c.SyncOkAsync(right);
        await b.SyncOkAsync(right);
        await b.SyncOkAsync(left);
        await a.SyncOkAsync(left);
        Assert.That(a.History.ReadAll().Single().MulticraftBonus, Is.EqualTo(6));
        Assert.That(b.Status.Locations, Has.Count.EqualTo(2));
        Assert.That(a.Canonical(), Is.EqualTo(c.Canonical()));
    }

    // 24
    [Test]
    public async Task MalformedRemoteMetadataIsRejectedWithoutTouchingHistory()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        SyncSummary valid = await a.SyncOkAsync(_shared);
        string descriptor = File.ReadAllText(_shared.Descriptor(valid.StreamId, 1));

        Guid unsupported = Guid.NewGuid(), relocated = Guid.NewGuid(), unknownMember = Guid.NewGuid(), oversized = Guid.NewGuid(),
            traversal = Guid.NewGuid();
        WriteDescriptor(unsupported, descriptor.Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal));
        WriteDescriptor(relocated, descriptor);
        WriteDescriptor(unknownMember, descriptor.Replace("{", "{\"path\":\"../../escape\",", StringComparison.Ordinal));
        WriteDescriptor(oversized, descriptor + new string(' ', 20000));
        WriteDescriptor(traversal, descriptor.Replace(valid.StreamId.ToString(), "../../../etc", StringComparison.Ordinal));
        Directory.CreateDirectory(Path.Combine(_shared.StreamsPath, "not-a-stream"));
        File.WriteAllText(Path.Combine(_shared.StreamsPath, "not-a-stream", "000000000001.json"), descriptor);
        File.WriteAllText(Path.Combine(_shared.StreamFolder(valid.StreamId), ".tmp-partial"), "partial");

        SyncSummary summary = await b.SyncAsync(_shared);
        Assert.That(summary.Outcome, Is.EqualTo(SyncOutcome.CompletedWithIssues));
        Assert.That(summary.ImportedBatches, Is.EqualTo(1), "The valid stream is still consumed.");
        Assert.That(summary.RejectedBatches, Is.EqualTo(5));
        Assert.That(summary.Issues.Select(i => i.RemoteStream),
            Is.EquivalentTo(new[] { unsupported, relocated, unknownMember, oversized, traversal }));
        Assert.That(summary.Issues.Select(i => i.Kind), Is.All.EqualTo(SyncIssueKinds.Invalid));
        Assert.That(summary.Issues.Select(i => i.Message), Has.All.Length.LessThanOrEqualTo(512));
        Assert.That(b.History.ReadAll().Select(c => c.Identity.Observation), Is.EqualTo(new[] { "1" }));
        Assert.That(File.Exists(Path.Combine(_root, "escape")), Is.False);

        void WriteDescriptor(Guid stream, string content)
        {
            Directory.CreateDirectory(_shared.StreamFolder(stream));
            File.WriteAllText(_shared.Descriptor(stream, 1), content);
            File.Copy(_shared.Payload(valid.StreamId, 1), _shared.Payload(stream, 1));
        }
    }

    [TestCase(2, false)]
    [TestCase(1, true)]
    public void InvalidNamespaceMarkerStopsSynchronizationBeforeBinding(int version, bool emptyNamespace)
    {
        Device b = NewDevice("b");
        if (!emptyNamespace)
            b.Write(Craft("b", "1"));
        Guid namespaceId = emptyNamespace ? Guid.Empty : Guid.NewGuid();
        File.WriteAllText(Path.Combine(_shared.Path, SyncProtocol.MarkerName),
            $"{{\"format\":\"ArtisanLogbookSync\",\"version\":{version},\"kind\":\"namespace\",\"namespace\":\"{namespaceId}\"}}");
        byte[] before = b.Canonical();

        Assert.ThrowsAsync<InvalidDataException>(() => b.SyncAsync(_shared));
        Assert.That(b.Canonical(), Is.EqualTo(before));
        Assert.That(b.Status.Locations, Is.Empty);
        Assert.That(b.Status.Publications, Is.Empty);
        Assert.That(_shared.StreamFolders(), Is.Empty);
    }

    [Test]
    public async Task LinksInSharedStorageAreNotFollowed()
    {
        Device a = NewDevice("a"), b = NewDevice("b");
        a.Write(Craft("a", "1"));
        SyncSummary valid = await a.SyncOkAsync(_shared);
        Guid linkedStream = Guid.NewGuid(), linkedFiles = Guid.NewGuid();
        try
        {
            Directory.CreateSymbolicLink(_shared.StreamFolder(linkedStream), _shared.StreamFolder(valid.StreamId));
            Directory.CreateDirectory(_shared.StreamFolder(linkedFiles));
            File.CreateSymbolicLink(_shared.Descriptor(linkedFiles, 1), _shared.Descriptor(valid.StreamId, 1));
            File.CreateSymbolicLink(_shared.Payload(linkedFiles, 1), _shared.Payload(valid.StreamId, 1));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Ignore($"Symbolic links are unavailable: {exception.Message}");
        }

        SyncSummary summary = await b.SyncOkAsync(_shared);
        Assert.That(summary.ImportedBatches, Is.EqualTo(1));
        Assert.That(summary.Cursors.Single().RemoteStream, Is.EqualTo(valid.StreamId));
        Assert.ThrowsAsync<InvalidDataException>(() => new LocalDirectoryStorage(_shared.Path).OpenReadAsync(
            StorageKey.Of("streams", linkedFiles.ToString("N"), "000000000001.json"), CancellationToken.None));
        Assert.That(summary.Issues, Is.Empty);
    }

    [TestCase("..")]
    [TestCase(".")]
    [TestCase("a/b")]
    [TestCase("a\\b")]
    [TestCase(".hidden")]
    [TestCase("trailing.")]
    [TestCase("")]
    [TestCase("C:")]
    [TestCase("name\n")]
    public void StorageKeysRejectPathTraversal(string segment) =>
        Assert.That(() => StorageKey.Of("streams", segment), Throws.InstanceOf<ArgumentException>());

    [Test]
    public async Task LocalDirectoryPublicationNeverReplacesAnExistingObject()
    {
        LocalDirectoryStorage storage = new(_shared.Path);
        StorageKey key = StorageKey.Of("streams", "x", "000000000001.json");
        Assert.That(await storage.PublishIfAbsentAsync(key, new MemoryStream(Encoding.UTF8.GetBytes("first")), CancellationToken.None),
            Is.EqualTo(PublishOutcome.Created));
        Assert.That(await storage.PublishIfAbsentAsync(key, new MemoryStream(Encoding.UTF8.GetBytes("second")), CancellationToken.None),
            Is.EqualTo(PublishOutcome.AlreadyExists));
        Assert.That(File.ReadAllText(Path.Combine(_shared.Path, "streams", "x", "000000000001.json")), Is.EqualTo("first"));
        StorageUnavailableException missing = Assert.ThrowsAsync<StorageUnavailableException>(() =>
            new LocalDirectoryStorage(Path.Combine(_root, "missing")).ListAsync(null, CancellationToken.None))!;
        Assert.That(missing.Kind, Is.EqualTo(StorageFailureKind.RootUnavailable));
        Assert.That(Directory.Exists(Path.Combine(_root, "missing")), Is.False);

        string fileRoot = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(fileRoot, "not a folder");
        StorageUnavailableException invalidRoot = Assert.ThrowsAsync<StorageUnavailableException>(() =>
            new LocalDirectoryStorage(fileRoot).ListAsync(null, CancellationToken.None))!;
        Assert.That(invalidRoot.Kind, Is.EqualTo(StorageFailureKind.RootUnavailable));
    }

    [Test]
    public async Task LocalDirectoryConcurrentPublicationCreatesOnlyOneImmutableObject()
    {
        LocalDirectoryStorage storage = new(_shared.Path);
        StorageKey key = StorageKey.Of("streams", "concurrent", "000000000001.json");
        string[] contents = Enumerable.Range(0, 4).Select(index => $"publisher-{index}").ToArray();
        TaskCompletionSource releasePublishers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GatedReadStream[] inputs = contents
            .Select(content => new GatedReadStream(Encoding.UTF8.GetBytes(content), releasePublishers))
            .ToArray();
        Task<PublishOutcome>[] publications = inputs
            .Select(input => storage.PublishIfAbsentAsync(key, input, CancellationToken.None))
            .ToArray();

        bool allPublishersPassedExistenceCheck = false;
        PublishOutcome[] outcomes;
        try
        {
            try
            {
                // The first stream read occurs after PublishIfAbsentAsync checks the destination.
                await Task.WhenAll(inputs.Select(input => input.Entered.Task)).WaitAsync(TimeSpan.FromSeconds(10));
                allPublishersPassedExistenceCheck = true;
            }
            catch (TimeoutException)
            {
            }
        }
        finally
        {
            releasePublishers.TrySetResult();
        }
        try
        {
            outcomes = await Task.WhenAll(publications).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            foreach (GatedReadStream input in inputs)
                input.Dispose();
        }

        Assert.That(allPublishersPassedExistenceCheck, Is.True);
        Assert.That(outcomes.Count(outcome => outcome == PublishOutcome.Created), Is.EqualTo(1));
        Assert.That(outcomes.Count(outcome => outcome == PublishOutcome.AlreadyExists), Is.EqualTo(contents.Length - 1));
        int winner = Array.IndexOf(outcomes, PublishOutcome.Created);
        string destination = Path.Combine(_shared.Path, "streams", "concurrent", key.Name);
        Assert.That(File.ReadAllText(destination), Is.EqualTo(contents[winner]));

        Assert.That(await storage.PublishIfAbsentAsync(key,
            new MemoryStream(Encoding.UTF8.GetBytes(contents[(winner + 1) % contents.Length])), CancellationToken.None),
            Is.EqualTo(PublishOutcome.AlreadyExists));
        Assert.That(File.ReadAllText(destination), Is.EqualTo(contents[winner]));
    }

    [Test]
    public async Task LocalDirectoryListingIgnoresExternalConflictCopies()
    {
        LocalDirectoryStorage storage = new(_shared.Path);
        string stream = Path.Combine(_shared.Path, "streams", "conflict-copy");
        Directory.CreateDirectory(stream);
        File.WriteAllText(Path.Combine(stream, "000000000001.json"), "canonical");
        File.WriteAllText(Path.Combine(stream, "000000000001 (conflicted copy).json"), "duplicate");

        IReadOnlyList<StorageEntry> entries = await storage.ListAsync(StorageKey.Of("streams", "conflict-copy"),
            CancellationToken.None);

        Assert.That(entries.Select(entry => entry.Name), Is.EqualTo(new[] { "000000000001.json" }));
        Assert.That(File.ReadAllText(Path.Combine(stream, "000000000001.json")), Is.EqualTo("canonical"));
    }

    private Device NewDevice(string name)
    {
        Device device = new(_root, name);
        _devices.Add(device);
        return device;
    }

    private Device CopyDevice(Device source, string name)
    {
        string target = Path.Combine(_root, name);
        foreach (string file in Directory.GetFiles(source.Root, "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(target, Path.GetRelativePath(source.Root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!file.EndsWith(".lock", StringComparison.Ordinal))
                File.Copy(file, destination);
        }
        return NewDevice(name);
    }

    private SharedDirectory NewShared(string name)
    {
        string path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return new SharedDirectory(path);
    }

    private static string OutboxPayload(Device device) =>
        Directory.GetFiles(Path.Combine(device.StateDirectory, SyncStateStore.OutboxFolderName), "*.alhistory").Single();

    /// <summary>Repeats manual cycles until a complete round publishes and imports nothing.</summary>
    private static async Task<int> ConvergeAsync(SharedDirectory shared, params Device[] devices)
    {
        for (int round = 1; round <= 8; round++)
        {
            bool changed = false;
            foreach (Device device in devices)
            {
                SyncSummary summary = await device.SyncOkAsync(shared);
                changed |= summary.PublishedBatches > 0 || summary.ImportedCanonicalChanges > 0;
            }
            if (!changed)
                return round;
        }
        Assert.Fail("The devices did not converge.");
        return 0;
    }

    private sealed class GatedReadStream(byte[] content, TaskCompletionSource release) : Stream
    {
        private readonly MemoryStream _content = new(content);
        private int _entered;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _content.Length;
        public override long Position { get => _content.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            WaitForRelease();
            return _content.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            SignalEntered();
            await release.Task.WaitAsync(cancellationToken);
            return await _content.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _content.Dispose();
            base.Dispose(disposing);
        }

        private void WaitForRelease()
        {
            SignalEntered();
            release.Task.GetAwaiter().GetResult();
        }

        private void SignalEntered()
        {
            if (Interlocked.Exchange(ref _entered, 1) == 0)
                Entered.TrySetResult();
        }
    }
}
