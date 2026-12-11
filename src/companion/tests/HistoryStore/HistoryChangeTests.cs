using System.Data.Common;
using System.Diagnostics;

using ArtisanLogbook.History;
using ArtisanLogbook.HistoryStore;

using Dapper;

using DuckDB.NET.Data;

using NUnit.Framework;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace Tests.HistoryStore;

[TestFixture]
public sealed class HistoryChangeTests
{
    private static readonly GameContext Retail = new(GameProject.Retail);
    private static readonly GameContext Forever = new(GameProject.Forever, "progression");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private string _directory = null!;
    private string _path = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ArtisanLogbook.Changes", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "history.duckdb");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void InsertsEnrichmentsAndEvidenceAreDiscoverableButReplaysAndRejectedWritesAreNot()
    {
        using Store store = new(_path);
        CraftObservation partial = Craft("one");
        Assert.That(store.GetCurrentRevision(), Is.Zero);
        Assert.That(store.Write(partial).Status, Is.EqualTo(CraftWriteStatus.Inserted));
        HistoryChangePage inserted = store.ReadChangesSince(0);
        Assert.That(inserted.Changes.Single(x => x.EntityType == HistoryEntityType.Craft).CraftIdentity, Is.EqualTo(partial.Identity));
        Assert.That(inserted.Changes.Select(x => x.EntityType),
            Is.EquivalentTo(new[] { HistoryEntityType.Character, HistoryEntityType.Recipe, HistoryEntityType.Craft }));
        long baseline = inserted.NextRevision;
        Assert.That(store.Write(partial).Status, Is.EqualTo(CraftWriteStatus.AlreadyPresent));
        Assert.That(store.Write(partial with { RecipeId = 999 }).Status, Is.EqualTo(CraftWriteStatus.Conflict));
        Assert.That(store.Write(partial with { RecipeId = -1 }).Status, Is.EqualTo(CraftWriteStatus.Invalid));
        Assert.That(store.GetCurrentRevision(), Is.EqualTo(baseline));

        CraftObservation enriched = partial with { ConcentrationSpent = 2, Reagents = [new(10, 4, 0.125m)], Outputs = [new(11, 2, 1)] };
        Assert.That(store.Write(enriched).Status, Is.EqualTo(CraftWriteStatus.Enriched));
        long first = store.GetCurrentRevision();
        CraftObservation evidence = enriched with
        {
            OutputEvidence = [new("source", [new(new(11, 2, 1), enriched.RecordedAt, new(), [])])],
            ConfigurationEvidence = [new("source", 1, "configuration")],
            RecipeSchematicEvidence = [new("source", "schematic")]
        };
        Assert.That(store.Write(evidence).Status, Is.EqualTo(CraftWriteStatus.Enriched));
        HistoryChangePage changes = store.ReadChangesSince(baseline);
        Assert.That(changes.Changes.Where(x => x.EntityType == HistoryEntityType.Craft).Select(x => x.Revision),
            Is.EqualTo(new[] { first, first + 1 }));
        CraftObservation current = changes.History.Crafts.Single();
        Assert.That(current, Is.EqualTo(evidence));
        Assert.That(current.ConfigurationEvidence, Is.EqualTo(evidence.ConfigurationEvidence));
        Assert.That(current.OutputEvidence, Is.EqualTo(evidence.OutputEvidence));
        Assert.That(current.RecipeSchematicEvidence, Is.EqualTo(evidence.RecipeSchematicEvidence));
        Assert.That(changes.History.Dimensions.Items.Select(x => x.Id), Is.EquivalentTo(new[] { 10, 11 }));
        Assert.That(store.Write(evidence).Status, Is.EqualTo(CraftWriteStatus.AlreadyPresent));
        Assert.That(store.ReadChangesSince(changes.NextRevision).Changes, Is.Empty);
    }

    [Test]
    public void FullCraftIdentitiesAndAllDimensionEnrichmentsRemainIndependent()
    {
        using Store store = new(_path);
        CraftObservation first = Craft("same");
        CraftObservation otherOrigin = first with { Identity = new("other-origin", "same"), Game = Forever };
        CraftDimensions initial = new([new(Retail, first.Character)], [new(Retail, 7)],
            [new(Retail, 8)], [new(Retail, 10)], [new(Retail, "expansion")])
        {
            RecipeReagentSlots = [new(Retail, 7, RecipeReagentDataSlotType.Reagent, 1)]
        };
        Assert.That(store.WriteBatch(new([first, otherOrigin], initial)).IsSuccessful, Is.True);
        HistoryChangePage inserted = store.ReadChangesSince(0);
        Assert.That(inserted.History.Crafts.Select(x => (x.Identity, x.Game)),
            Is.EquivalentTo(new[] { (first.Identity, Retail), (otherOrigin.Identity, Forever) }));
        CraftDimensions enriched = new([new(Retail, first.Character, "Crafter", "MAGE")],
            [new(Retail, 7, "Recipe", 8, "expansion", 3)],
            [new(Retail, 8, "Profession")], [new(Retail, 10, "Item", 2)], [new(Retail, "expansion", "Expansion")])
        {
            RecipeReagentSlots = [new(Retail, 7, RecipeReagentDataSlotType.Reagent, 1, 2,
                RecipeReagentType.Basic, false, 0, [10])]
        };
        Assert.That(store.WriteDimensions(enriched).IsSuccessful, Is.True);
        HistoryChangePage page = store.ReadChangesSince(inserted.NextRevision);
        Assert.That(page.Changes.Select(x => x.EntityType), Is.EquivalentTo(new[]
        {
            HistoryEntityType.Character, HistoryEntityType.Recipe, HistoryEntityType.Profession,
            HistoryEntityType.Item, HistoryEntityType.Expansion, HistoryEntityType.RecipeReagentSlot
        }));
        Assert.That(page.Changes.All(x => x.Game == Retail), Is.True);
        RecipeReagentSlot slot = page.History.Dimensions.RecipeReagentSlots.Single();
        Assert.That(slot with { CandidateItemIds = null },
            Is.EqualTo(enriched.RecipeReagentSlots.Single() with { CandidateItemIds = null }));
        Assert.That(slot.CandidateItemIds, Is.EqualTo(new[] { 10 }));
        Assert.That(store.WriteDimensions(enriched).Status, Is.EqualTo(DimensionWriteStatus.AlreadyPresent));
        Assert.That(store.GetCurrentRevision(), Is.EqualTo(page.NextRevision));
    }

    [Test]
    public void DimensionsAndPlaceholdersTrackActualChangesAcrossContextsAndCompositeKeys()
    {
        using Store store = new(_path);
        Assert.That(store.Write(Craft("one")).IsSuccessful, Is.True);
        long baseline = store.GetCurrentRevision();
        CraftDimensions metadata = new([new(Retail, new("character"), "Crafter")],
            [new(Retail, 7, "Recipe", 8, "expansion"), new(Forever, 7, "Forever")],
            [new(Retail, 8, "Profession", 9)], [new(Retail, 10, "Item")], [new(Retail, "expansion", "Expansion")])
        {
            RecipeReagentSlots =
            [
                new(Retail, 7, null, 1),
                new(Retail, 7, RecipeReagentDataSlotType.Reagent, 1, RequiredQuantity: 2, CandidateItemIds: [10, 12]),
                new(Forever, 7, RecipeReagentDataSlotType.Reagent, 1)
            ]
        };
        Assert.That(store.WriteDimensions(metadata).IsSuccessful, Is.True);
        HistoryChangePage page = store.ReadChangesSince(baseline);
        Assert.That(page.Changes.Count(x => x.EntityType == HistoryEntityType.Recipe), Is.EqualTo(2));
        Assert.That(page.Changes.Count(x => x.EntityType == HistoryEntityType.RecipeReagentSlot), Is.EqualTo(3));
        Assert.That(page.Changes.Where(x => x.EntityType == HistoryEntityType.RecipeReagentSlot)
            .Select(x => (x.Game, x.DimensionKey, x.DataSlotType, x.DataSlotIndex)).Distinct().Count(), Is.EqualTo(3));
        Assert.That(page.Changes.Any(x => x.EntityType == HistoryEntityType.Item && x.DimensionKey == "12"), Is.True);
        Assert.That(page.Changes.Any(x => x.EntityType == HistoryEntityType.Profession && x.DimensionKey == "9"), Is.True);
        long revision = page.NextRevision;
        Assert.That(store.WriteDimensions(metadata).Status, Is.EqualTo(DimensionWriteStatus.AlreadyPresent));
        Assert.That(store.GetCurrentRevision(), Is.EqualTo(revision));

        CraftDimensions enrichment = CraftDimensions.Empty with { Items = [new(Retail, 12, "Previously a reference", 2)] };
        Assert.That(store.WriteDimensions(enrichment).Status, Is.EqualTo(DimensionWriteStatus.Enriched));
        page = store.ReadChangesSince(revision);
        Assert.That(page.Changes, Has.Count.EqualTo(1));
        Assert.That(page.Changes.Single().DimensionKey, Is.EqualTo("12"));
        Assert.That(page.History.Dimensions.Items.Single(), Is.EqualTo(enrichment.Items.Single()));
        revision = page.NextRevision;
        Assert.That(store.WriteDimensions(enrichment).Status, Is.EqualTo(DimensionWriteStatus.AlreadyPresent));
        Assert.That(store.WriteDimensions(CraftDimensions.Empty with { Recipes = [new(Retail, 7, ProfessionId: 99)] }).IsSuccessful, Is.False);
        Assert.That(store.WriteDimensions(CraftDimensions.Empty with { Items = [new(Retail, -1)] }).IsSuccessful, Is.False);
        Assert.That(store.GetCurrentRevision(), Is.EqualTo(revision));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BatchesAndStagedImportsRollbackLateConflictAndCancellationAndRecover(bool staged)
    {
        using Store store = new(_path);
        Assert.That(store.Write(Craft("existing")).IsSuccessful, Is.True);
        long baseline = store.GetCurrentRevision();
        CraftDimensions dimensions = CraftDimensions.Empty with { Items = [new(Forever, 50, "new")] };
        Assert.That(Import([Craft("new"), Craft("existing") with { RecipeId = 999 }]), Is.False);
        AssertUnchanged();
        using CancellationTokenSource cancellation = new();
        if (staged)
            Assert.Throws<OperationCanceledException>(() => Import(CancelledCrafts(), cancellation.Token));
        else
            Assert.Throws<OperationCanceledException>(() => store.WriteBatch(new(
                new HistoryStorePerformanceTests.PausedImport([Craft("cancelled"), Craft("last")], cancellation.Cancel),
                dimensions), cancellation.Token));
        AssertUnchanged();
        Assert.That(Import([Craft("new"), Craft("existing") with { ConcentrationSpent = 1 }]), Is.True);
        HistoryChangePage page = store.ReadChangesSince(baseline);
        Assert.That(page.Changes.Where(x => x.EntityType == HistoryEntityType.Craft).Select(x => x.CraftIdentity),
            Is.EquivalentTo(new[] { Craft("new").Identity, Craft("existing").Identity }));
        Assert.That(page.Changes.Any(x => x.EntityType == HistoryEntityType.Item && x.Game == Forever), Is.True);
        Assert.That(page.Changes.Min(x => x.Revision), Is.EqualTo(baseline + 1), "Aborted allocations are transactional.");
        long committed = page.NextRevision;
        Assert.That(Import([Craft("new"), Craft("existing") with { ConcentrationSpent = 1 }]), Is.True);
        Assert.That(store.GetCurrentRevision(), Is.EqualTo(committed));

        bool Import(IEnumerable<CraftObservation> crafts, CancellationToken token = default) => staged
            ? store.WriteStagedHistory([dimensions], crafts, token).IsSuccessful
            : store.WriteBatch(new(crafts.ToArray(), dimensions), token).IsSuccessful;
        IEnumerable<CraftObservation> CancelledCrafts()
        {
            yield return Craft("cancelled");
            cancellation.Cancel();
            yield return Craft("last");
        }
        void AssertUnchanged()
        {
            Assert.That(store.GetCurrentRevision(), Is.EqualTo(baseline));
            Assert.That(store.ReadChangesSince(baseline).Changes, Is.Empty);
            Assert.That(store.ReadAll().Single().Identity, Is.EqualTo(Craft("existing").Identity));
            Assert.That(store.ReadDimensions().Items, Is.Empty);
        }
    }

    [Test]
    public void PaginationUsesAnExclusiveCursorAndAFixedUpperBoundaryWithoutLosingLaterEnrichment()
    {
        using Store store = new(_path);
        Assert.That(store.WriteBatch(new(Enumerable.Range(0, 7).Select(x => Craft(x.ToString())).ToArray(),
            CraftDimensions.Empty)).IsSuccessful, Is.True);
        HistoryChangePage page = store.ReadChangesSince(0, 2);
        long upper = page.UpperRevision;
        List<HistoryChange> all = [.. page.Changes];
        Assert.That(store.Write(Craft("0") with { ConcentrationSpent = 1 }).IsSuccessful, Is.True);
        while (page.HasMore)
        {
            page = store.ReadChangesSince(page.NextRevision, 2, throughRevision: upper);
            Assert.That(page.Changes.Count, Is.InRange(1, 2));
            all.AddRange(page.Changes);
        }
        Assert.That(all.Select(x => x.Revision), Is.EqualTo(Enumerable.Range(1, (int)upper).Select(x => (long)x)));
        Assert.That(page.NextRevision, Is.EqualTo(upper));
        HistoryChangePage completed = store.ReadChangesSince(upper, 2, throughRevision: upper);
        Assert.That(completed.Changes, Is.Empty);
        Assert.That(completed.HasMore, Is.False);
        Assert.That(completed.NextRevision, Is.EqualTo(upper));
        HistoryChangePage later = store.ReadChangesSince(upper);
        Assert.That(later.Changes.Single().CraftIdentity, Is.EqualTo(Craft("0").Identity));
        Assert.That(later.History.Crafts.Single().ConcentrationSpent, Is.EqualTo(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ReadChangesSince(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ReadChangesSince(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ReadChangesSince(0, 501));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ReadChangesSince(long.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ReadChangesSince(2, throughRevision: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ReadChangesSince(0, throughRevision: long.MaxValue));
    }

    [Test]
    public async Task PageIdentitiesAndCanonicalContentsShareASnapshotAcrossConcurrentCommits()
    {
        using ManualResetEventSlim selected = new();
        using ManualResetEventSlim release = new();
        using Store store = new(_path)
        {
            ReadCheckpoint = checkpoint =>
            {
                if (checkpoint != "HistoryChanges") return;
                selected.Set();
                Assert.That(release.Wait(Timeout), Is.True);
            }
        };
        Assert.That(store.Write(Craft("one")).IsSuccessful, Is.True);
        long baseline = store.GetCurrentRevision();
        Task<HistoryChangePage> read = Task.Run(() => store.ReadChangesSince(0));
        try
        {
            Assert.That(selected.Wait(Timeout), Is.True);
            Assert.That(store.Write(Craft("one") with { ConcentrationSpent = 4 }).IsSuccessful, Is.True);
            Assert.That(store.WriteDimensions(CraftDimensions.Empty with { Recipes = [new(Retail, 7, "New name")] }).IsSuccessful, Is.True);
        }
        finally { release.Set(); }
        HistoryChangePage snapshot = await read.WaitAsync(Timeout);
        Assert.That(snapshot.UpperRevision, Is.EqualTo(baseline));
        Assert.That(snapshot.History.Crafts.Single().ConcentrationSpent, Is.Null);
        Assert.That(snapshot.History.Dimensions.Recipes.Single().Name, Is.Null);
        HistoryChangePage next = store.ReadChangesSince(snapshot.NextRevision);
        Assert.That(next.History.Crafts.Single().ConcentrationSpent, Is.EqualTo(4));
        Assert.That(next.History.Dimensions.Recipes.Single().Name, Is.EqualTo("New name"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UncommittedChangesCannotAdvanceAReaderAndRollbackReusesRevisions(bool rollback)
    {
        using Store store = new(_path);
        Assert.That(store.Write(Craft("existing")).IsSuccessful, Is.True);
        long baseline = store.GetCurrentRevision();
        using ManualResetEventSlim pending = new();
        using ManualResetEventSlim release = new();
        Task<StagedHistoryWriteResult> write = Task.Run(() => store.WriteStagedHistory([], Paused()));
        HistoryChangePage page;
        try
        {
            Assert.That(pending.Wait(Timeout), Is.True);
            page = store.ReadChangesSince(baseline);
            Assert.That(page.Changes, Is.Empty);
            Assert.That(page.NextRevision, Is.EqualTo(baseline));
            Assert.That(page.UpperRevision, Is.EqualTo(baseline));
        }
        finally { release.Set(); }
        Assert.That((await write.WaitAsync(Timeout)).IsSuccessful, Is.EqualTo(!rollback));
        Assert.That(store.Write(Craft("after")).IsSuccessful, Is.True);
        HistoryChangePage after = store.ReadChangesSince(page.NextRevision);
        Assert.That(after.Changes.First().Revision, Is.EqualTo(baseline + 1));
        Assert.That(after.Changes.Where(x => x.EntityType == HistoryEntityType.Craft).Select(x => x.CraftIdentity),
            Is.EquivalentTo(rollback ? new[] { Craft("after").Identity } : new[] { Craft("pending").Identity, Craft("after").Identity }));

        IEnumerable<CraftObservation> Paused()
        {
            yield return Craft("pending");
            pending.Set();
            Assert.That(release.Wait(Timeout), Is.True);
            if (rollback) yield return Craft("existing") with { RecipeId = 999 };
        }
    }

    [Test]
    public void TransactionalAllocatorRejectsOverlappingConnectionsInsteadOfPublishingRevisionsOutOfOrder()
    {
        using Store store = new(_path);
        Assert.That(store.Write(Craft("one")).IsSuccessful, Is.True);
        long baseline = store.GetCurrentRevision();
        using DuckDBConnection first = Open();
        using DuckDBConnection second = Open();
        TestContext.Out.WriteLine($"Allocator ordering verified with DuckDB {first.ExecuteScalar<string>("SELECT version()")}.");
        using (DbTransaction earlier = first.BeginTransaction())
        {
            first.QuerySingle<long>(
                "UPDATE HistoryRevision SET CurrentRevision = CurrentRevision + 1 WHERE Id = 1 RETURNING CurrentRevision", transaction: earlier);
            using (DbTransaction overlapping = second.BeginTransaction())
            {
                Assert.That(second.ExecuteScalar<long>("SELECT CurrentRevision FROM HistoryRevision", transaction: overlapping),
                    Is.EqualTo(baseline));
                Assert.Throws<DuckDBException>(() =>
                    second.QuerySingle<long>(
                        "UPDATE HistoryRevision SET CurrentRevision = CurrentRevision + 1 WHERE Id = 1 RETURNING CurrentRevision",
                        transaction: overlapping));
            }
            Assert.That(store.GetCurrentRevision(), Is.EqualTo(baseline));
            earlier.Rollback();
        }
        using (DbTransaction stale = second.BeginTransaction())
        {
            Assert.That(second.ExecuteScalar<long>("SELECT CurrentRevision FROM HistoryRevision", transaction: stale),
                Is.EqualTo(baseline));
            Assert.That(store.Write(Craft("two")).IsSuccessful, Is.True);
            Assert.Throws<DuckDBException>(() => second.QuerySingle<long>(
                "UPDATE HistoryRevision SET CurrentRevision = CurrentRevision + 1 WHERE Id = 1 RETURNING CurrentRevision",
                transaction: stale));
        }
        Assert.That(store.ReadChangesSince(baseline).Changes.Single().Revision, Is.EqualTo(baseline + 1));
    }

    [Test]
    public void MigrationBackfillsAllExistingEntitiesAndSurvivesReopeningReadOnly()
    {
        CraftObservation craft = Craft("legacy") with { ConfigurationEvidence = [new("source", 1, "payload")] };
        using (Store original = new(_path))
        {
            Assert.That(original.Write(craft).IsSuccessful, Is.True);
            Assert.That(original.WriteDimensions(CraftDimensions.Empty with
            {
                Items = [new(Forever, 5, "Unreferenced")],
                RecipeReagentSlots = [new(Retail, 7, RecipeReagentDataSlotType.ModifiedReagent, 2, CandidateItemIds: [10])]
            }).IsSuccessful, Is.True);
        }
        MakeLegacy();
        using (Store legacyReader = new(_path, readOnly: true))
            Assert.Throws<InvalidOperationException>(() => legacyReader.ReadChangesSince(0));
        long baseline;
        using (Store migrated = new(_path))
        {
            Assert.That(migrated.SchemaVersion, Is.EqualTo(3));
            HistoryChangePage page = migrated.ReadChangesSince(0);
            baseline = page.NextRevision;
            Assert.That(page.Changes, Has.Count.EqualTo(6));
            Assert.That(page.History.Crafts.Single(), Is.EqualTo(craft));
            Assert.That(page.History.Crafts.Single().ConfigurationEvidence, Is.EqualTo(craft.ConfigurationEvidence));
            Assert.That(page.History.Dimensions.Items, Does.Contain(new ItemDimension(Forever, 5, "Unreferenced")));
            Assert.That(page.Changes.Single(x => x.EntityType == HistoryEntityType.RecipeReagentSlot).DataSlotIndex, Is.EqualTo(2));
            Assert.That(migrated.Write(craft).Status, Is.EqualTo(CraftWriteStatus.AlreadyPresent));
            Assert.That(migrated.GetCurrentRevision(), Is.EqualTo(baseline));
        }
        using (Store readOnly = new(_path, readOnly: true))
        {
            Assert.That(readOnly.GetCurrentRevision(), Is.EqualTo(baseline));
            Assert.That(readOnly.ReadChangesSince(0).NextRevision, Is.EqualTo(baseline));
            _ = readOnly.ReadHistory();
            _ = readOnly.ReadStatus();
            _ = readOnly.Analyze(new(new CraftQuery(Retail)));
            Assert.That(readOnly.GetCurrentRevision(), Is.EqualTo(baseline));
        }
        using Store restarted = new(_path);
        Assert.That(restarted.Write(craft with { ConcentrationSpent = 5 }).IsSuccessful, Is.True);
        Assert.That(restarted.ReadChangesSince(baseline).Changes.Single().Revision, Is.EqualTo(baseline + 1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FailedMigrationRollsBackAndCanBeRetriedWithoutLosingHistory(bool afterBackfill)
    {
        using (Store store = new(_path)) Assert.That(store.Write(Craft("legacy")).IsSuccessful, Is.True);
        MakeLegacy();
        using (DuckDBConnection connection = Open())
        {
            if (afterBackfill)
                ReplaceMarker(connection, "CHECK (Version = 2)");
            else
                connection.Execute("CREATE TABLE HistoryChange (BlockMigration INTEGER)");
        }
        Assert.Throws<DuckDBException>(() => new Store(_path));
        using (DuckDBConnection connection = Open())
        {
            Assert.That(connection.ExecuteScalar<int>("SELECT MAX(Version) FROM __HistoryStoreMigration"), Is.EqualTo(2));
            Assert.That(connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Craft"), Is.EqualTo(1));
            Assert.That(connection.ExecuteScalar<long>("SELECT COUNT(*) FROM information_schema.tables WHERE table_name = 'HistoryRevision'"), Is.Zero);
            if (afterBackfill)
            {
                Assert.That(connection.ExecuteScalar<long>(
                    "SELECT COUNT(*) FROM information_schema.tables WHERE table_name = 'HistoryChange'"), Is.Zero);
                ReplaceMarker(connection, "");
            }
            else
                connection.Execute("DROP TABLE HistoryChange");
        }
        using Store recovered = new(_path);
        Assert.That(recovered.ReadChangesSince(0).History.Crafts.Single(), Is.EqualTo(Craft("legacy")));

        static void ReplaceMarker(DuckDBConnection connection, string constraint) => connection.Execute($"""
            ALTER TABLE __HistoryStoreMigration RENAME TO OldMarker;
            CREATE TABLE __HistoryStoreMigration (Version INTEGER PRIMARY KEY {constraint}, AppliedAt VARCHAR NOT NULL);
            INSERT INTO __HistoryStoreMigration SELECT * FROM OldMarker;
            DROP TABLE OldMarker
            """);
    }

    [Test]
    public void CancelledChangeReadsNeverReturnAPartialPageOrModifyTheJournal()
    {
        using CancellationTokenSource cancellation = new();
        using Store store = new(_path)
        {
            ReadCheckpoint = checkpoint =>
            {
                if (checkpoint == "HistoryChanges") cancellation.Cancel();
            }
        };
        Assert.That(store.Write(Craft("one")).IsSuccessful, Is.True);
        long baseline = store.GetCurrentRevision();
        Assert.Throws<OperationCanceledException>(() => store.ReadChangesSince(0, cancellationToken: cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => store.ReadChangesSince(0, cancellationToken: cancellation.Token));
        Assert.That(store.GetCurrentRevision(), Is.EqualTo(baseline));
    }

    [Test]
    public void ModeratelyLargeHistoryHasBoundedIncrementalReadsAndStableRestartCursor()
    {
        const int count = 5000;
        long baseline;
        using (Store store = new(_path))
        {
            Assert.That(store.WriteStagedHistory([], Enumerable.Range(0, count).Select(i => Craft(i.ToString()))).IsSuccessful, Is.True);
            baseline = store.GetCurrentRevision();
        }
        using Store reopened = new(_path);
        Assert.That(reopened.GetCurrentRevision(), Is.EqualTo(baseline));
        Assert.That(reopened.Write(Craft("1000") with { ConcentrationSpent = 3 }).IsSuccessful, Is.True);
        Stopwatch timer = Stopwatch.StartNew();
        HistoryChangePage page = reopened.ReadChangesSince(baseline, 1);
        timer.Stop();
        TestContext.Out.WriteLine($"Incremental read over {count} crafts: {timer.ElapsedMilliseconds} ms.");
        Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)));
        Assert.That(page.Changes, Has.Count.EqualTo(1));
        Assert.That(page.History.Crafts.Single().Identity, Is.EqualTo(Craft("1000").Identity));
        Assert.That(page.History.Dimensions.Characters, Has.Count.EqualTo(1));
        Assert.That(page.HasMore, Is.False);
    }

    [Test]
    public void DatabaseIdentityIsStableAcrossReopenAndCopyButNewForANewDatabase()
    {
        Guid id;
        using (Store store = new(_path))
        {
            id = store.GetDatabaseId();
            Assert.That(store.Write(Craft("one")).IsSuccessful, Is.True);
        }
        using (Store reopened = new(_path))
            Assert.That(reopened.GetDatabaseId(), Is.EqualTo(id));
        using (Store readOnly = new(_path, readOnly: true))
            Assert.That(readOnly.GetDatabaseId(), Is.EqualTo(id));
        string copy = Path.Combine(_directory, "copy.duckdb");
        File.Copy(_path, copy);
        using (Store copied = new(copy))
            Assert.That(copied.GetDatabaseId(), Is.EqualTo(id));
        Assert.That(Store.Erase(_path), Is.True);
        using Store recreated = new(_path);
        Assert.That(recreated.GetDatabaseId(), Is.Not.EqualTo(id));
    }

    [Test]
    public void RevisionMarksAreKeptPerRevisionAndNotReproducedByARestoredCopy()
    {
        using (Store store = new(_path))
            Assert.That(store.Write(Craft("one")).IsSuccessful, Is.True);
        string backup = Path.Combine(_directory, "backup.duckdb");
        File.Copy(_path, backup);

        HistoryRevisionMark mark;
        IReadOnlyList<HistoryChange> journal;
        using (Store store = new(_path))
        {
            Assert.That(store.Write(Craft("two")).IsSuccessful, Is.True);
            mark = store.MarkCurrentRevision();
            Assert.That(mark.Revision, Is.EqualTo(store.GetCurrentRevision()));
            Assert.That(store.MarkCurrentRevision(), Is.EqualTo(mark), "A marked revision keeps its mark.");
            journal = store.ReadChangesSince(0).Changes;
            Assert.That(store.Write(Craft("three")).IsSuccessful, Is.True);
            Assert.That(store.MarkCurrentRevision(), Is.Not.EqualTo(mark));
            Assert.That(store.ContainsRevisionMark(mark), Is.True);
            Assert.That(store.ContainsRevisionMark(mark with { Token = Guid.NewGuid() }), Is.False);
        }
        using (Store readOnly = new(_path, readOnly: true))
            Assert.That(readOnly.ContainsRevisionMark(mark), Is.True);
        string copy = Path.Combine(_directory, "copy.duckdb");
        File.Copy(_path, copy);
        using (Store copied = new(copy))
            Assert.That(copied.ContainsRevisionMark(mark), Is.True);

        File.Copy(backup, _path, overwrite: true);
        using Store restored = new(_path);
        Assert.That(restored.ContainsRevisionMark(mark), Is.False);
        Assert.That(restored.Write(Craft("two")).IsSuccessful, Is.True);
        Assert.That(restored.ReadChangesSince(0).Changes, Is.EqualTo(journal),
            "The restored copy reproduces the journal through the marked revision.");
        Assert.That(restored.ContainsRevisionMark(mark), Is.False);
    }

    [Test]
    public void DatabasesCreatedBeforeIdentityGainOneWhenAWriterOpensThem()
    {
        using (Store original = new(_path))
            Assert.That(original.Write(Craft("legacy")).IsSuccessful, Is.True);
        using (DuckDBConnection connection = Open())
            connection.Execute("DROP TABLE HistoryDatabase");
        using (Store readOnly = new(_path, readOnly: true))
            Assert.Throws<InvalidOperationException>(() => readOnly.GetDatabaseId());
        MakeLegacy();
        Guid id;
        using (Store migrated = new(_path))
        {
            id = migrated.GetDatabaseId();
            Assert.That(migrated.ReadChangesSince(0).History.Crafts.Single().Identity, Is.EqualTo(Craft("legacy").Identity));
        }
        using Store reopened = new(_path);
        Assert.That(reopened.GetDatabaseId(), Is.EqualTo(id));
    }

    // Staged imports may repeat an identity; later occurrences must see earlier ones, across chunk boundaries.
    [TestCase(2)]
    [TestCase(512)]
    public void RepeatedObservationsWithinABatchMatchSequentialWrites(int chunkSize)
    {
        CraftObservation existing = Craft("existing");
        CraftObservation partial = Craft("a");
        CraftObservation enriched = partial with { ConcentrationSpent = 2, Reagents = [new(10, 4, 0.125m)], Outputs = [new(11, 2, 1)] };
        CraftObservation evidence = enriched with { ConfigurationEvidence = [new("source", 1, "configuration")] };
        CraftObservation[] batch =
        [
            partial, Craft("b") with { Game = Forever }, partial, enriched, existing with { HasIngenuityProc = false },
            Craft("c") with { RecipeId = 8, ProfessionId = 9, ProfessionExpansionKey = "expansion" },
            evidence, enriched, Craft("b") with { Game = Forever, Outputs = [new(12, null, null)] }, partial
        ];

        string sequentialPath = Path.Combine(_directory, "sequential.duckdb");
        List<CraftWriteResult> sequential = [];
        IReadOnlyList<HistoryChange> expectedJournal;
        CraftHistory expectedHistory;
        using (Store reference = new(sequentialPath))
        {
            Assert.That(reference.Write(existing).IsSuccessful, Is.True);
            sequential.AddRange(batch.Select(reference.Write));
            expectedJournal = reference.ReadChangesSince(0, Store.MaximumChangePageSize).Changes;
            expectedHistory = reference.ReadHistory();
        }
        Assert.That(sequential.Select(x => x.Status), Is.EqualTo(new[]
        {
            CraftWriteStatus.Inserted, CraftWriteStatus.Inserted, CraftWriteStatus.AlreadyPresent, CraftWriteStatus.Enriched,
            CraftWriteStatus.Enriched, CraftWriteStatus.Inserted, CraftWriteStatus.Enriched, CraftWriteStatus.AlreadyPresent,
            CraftWriteStatus.Enriched, CraftWriteStatus.AlreadyPresent
        }));

        using (Store staged = new(_path) { WriteChunkSize = chunkSize })
        {
            Assert.That(staged.Write(existing).IsSuccessful, Is.True);
            StagedHistoryWriteResult result = staged.WriteStagedHistory([], batch);
            Assert.That((result.InsertedCrafts, result.AlreadyPresentCrafts, result.EnrichedCrafts), Is.EqualTo((3L, 3L, 4L)));
            Assert.That(staged.ReadChangesSince(0, Store.MaximumChangePageSize).Changes, Is.EqualTo(expectedJournal));
            Assert.That(staged.ReadHistory(), Is.EqualTo(expectedHistory).Using<CraftHistory>(SameHistory));
        }
    }

    [TestCase(2)]
    [TestCase(512)]
    public void ContradictionLaterInABatchRejectsEarlierInsertsEnrichmentsAndPlaceholders(int chunkSize)
    {
        using Store store = new(_path) { WriteChunkSize = chunkSize };
        Assert.That(store.Write(Craft("existing")).IsSuccessful, Is.True);
        Assert.That(store.Write(Craft("known") with { ConcentrationSpent = 1 }).IsSuccessful, Is.True);
        long revision = store.GetCurrentRevision();
        CraftHistory before = store.ReadHistory();

        CraftObservation[] distinct =
        [
            Craft("a") with { Reagents = [new(20, 1, null)] }, Craft("existing") with { ConcentrationSpent = 1 },
            Craft("b") with { RecipeId = 99 }, Craft("c"), Craft("known") with { ConcentrationSpent = 4 }, Craft("d")
        ];
        CraftHistoryBatchWriteResult result = store.WriteBatch(new(distinct, CraftDimensions.Empty));
        Assert.That(result.IsSuccessful, Is.False);
        Assert.That(result.CraftConflicts.Select(x => x.Identity), Is.EqualTo(new[] { Craft("known").Identity }));
        Assert.That((result.InsertedCrafts, result.EnrichedCrafts), Is.EqualTo((0, 0)));
        Assert.That(result.Observations, Is.Empty);

        CraftObservation partial = Craft("a") with { Reagents = [new(20, 1, null)] };
        CraftObservation[] batch =
        [
            partial, Craft("existing") with { ConcentrationSpent = 1 }, Craft("b") with { RecipeId = 99 },
            partial with { ConcentrationSpent = 4 }, Craft("c"), partial with { ConcentrationSpent = 5 }, Craft("d")
        ];
        StagedHistoryWriteResult staged = store.WriteStagedHistory([], batch);
        Assert.That(staged.IsSuccessful, Is.False);
        Assert.That(staged.CraftConflicts.Select(x => x.Identity), Is.EqualTo(new[] { partial.Identity }));

        Assert.That(store.GetCurrentRevision(), Is.EqualTo(revision));
        Assert.That(store.ReadHistory(), Is.EqualTo(before).Using<CraftHistory>(SameHistory));
        Assert.That(store.Write(Craft("e")).IsSuccessful, Is.True);
        Assert.That(store.ReadChangesSince(revision).Changes.Select(x => x.Revision), Is.EqualTo(new[] { revision + 1 }),
            "Rolled-back revisions are reused without gaps.");
    }

    private static bool SameHistory(CraftHistory left, CraftHistory right) =>
        left.Crafts.SequenceEqual(right.Crafts) &&
        left.Dimensions.Characters.SequenceEqual(right.Dimensions.Characters) &&
        left.Dimensions.Recipes.SequenceEqual(right.Dimensions.Recipes) &&
        left.Dimensions.Professions.SequenceEqual(right.Dimensions.Professions) &&
        left.Dimensions.Items.SequenceEqual(right.Dimensions.Items) &&
        left.Dimensions.Expansions.SequenceEqual(right.Dimensions.Expansions) &&
        left.Dimensions.RecipeReagentSlots.SequenceEqual(right.Dimensions.RecipeReagentSlots);

    private static CraftObservation Craft(string id) =>
        new(new("origin", id), Retail, DateTimeOffset.Parse("2026-11-29T12:00:00Z"), 7, new("character"));

    private DuckDBConnection Open()
    {
        DuckDBConnection connection = new($"Data Source={_path}");
        connection.Open();
        return connection;
    }

    private void MakeLegacy()
    {
        using DuckDBConnection connection = Open();
        connection.Execute("""
            DROP TABLE HistoryChange;
            DROP TABLE HistoryRevision;
            UPDATE __HistoryStoreMigration SET Version = 2
            """);
    }
}
