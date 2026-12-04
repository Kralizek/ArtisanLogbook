using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using ArtisanLogbook.Cli;
using ArtisanLogbook.History;
using ArtisanLogbook.HistoryExchange;
using ArtisanLogbook.ImportService;
using ArtisanLogbook.Runtime;

using NUnit.Framework;

using Spectre.Console.Testing;

using Store = ArtisanLogbook.HistoryStore.HistoryStore;

namespace Tests.Cli;

[TestFixture]
public sealed class HistoryExchangeTests
{
    private static readonly GameContext Retail = new(GameProject.Retail);
    private static readonly GameContext Future = new((GameProject)12345, "Ruleset-A");
    private static readonly DateTimeOffset RecordedAt = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.FromHours(5.5)).AddTicks(1234567);
    private static readonly CharacterIdentity Character = new("character:Test");
    private const decimal ExactReturn = 0.1234567890123456789012345678m;
    private string _directory = null!;
    private ApplicationPaths _paths = null!;
    private string _bundle = null!;
    private string _database = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ArtisanLogbook.Exchange.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _paths = new(CompanionPlatform.Linux, _directory, _directory, null, _directory, _directory);
        _bundle = Path.Combine(_directory, "crafts.alhistory");
        _database = _paths.ResolveDatabase(null);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public async Task RoundTripPreservesAllCanonicalDataAndReplayIsANoOp()
    {
        string source = Path.Combine(_directory, "source.duckdb");
        CraftObservation detailed = Craft("01K-DURABLE", Retail) with
        {
            ProfessionId = 3,
            ProfessionExpansionKey = "midnight",
            ConcentrationSpent = 0,
            IngenuityRefund = 7,
            ConcentrationCurrencyId = 8,
            HasIngenuityProc = false,
            HasResourcefulnessProc = true,
            MulticraftBonus = 0,
            Provenance = new("recorder:v1", long.MaxValue, 21, 22, "sess", "evidence"),
            Reagents = [new(9, long.MaxValue, ExactReturn, RecipeReagentType.Basic), new(6, null, 0)],
            Outputs = [new(5, 2, null), new(5, null, 3)],
            InputsComplete = false,
            ResourcefulnessComplete = true,
            OutputsComplete = false,
            OutputEvidence = [new("recorder:v1",
                [new(new(5, 2, 4), RecordedAt, new(1, 0, 8, false, 7), [new(9, null, ExactReturn)], 42, true, 21),
                 new(new(5, null, 3), RecordedAt.AddTicks(-1), new(), [])], Complete: null)],
            ConfigurationEvidence = [new("recorder:v1", 10, "opaque text \u00e9"), new("recorder:v2", 2, "{ }")],
            RecipeSchematicEvidence = [new("recorder:v1", "historical schematic")]
        };
        CraftObservation partial = Craft("02-unknown", Future) with
        {
            Reagents = [],
            Outputs = [],
            InputsComplete = true
        };
        CraftDimensions dimensions = new([new(Retail, Character, "Test", "MAGE")],
            [new(Future, 7, "Other context"), new(Retail, 7, "Retail recipe", 3, "midnight", 5)],
            [new(Retail, 3, "Skill", 2)], [new(Retail, 42, "Unreferenced item", 2)],
            [new(Retail, "midnight", "Midnight")])
        {
            RecipeReagentSlots =
            [
                new(Retail, 7, RecipeReagentDataSlotType.ModifiedReagent, 1, 2, RecipeReagentType.Basic, false, 0, [9, 6]),
                new(Future, 7, null, 1)
            ]
        };
        Seed(source, new([partial, detailed], dimensions));
        byte[] sourceBefore = File.ReadAllBytes(source);
        Assert.That((await Run("history", "export", "crafts.alhistory", "--database", source)).Exit, Is.Zero);

        (int exit, string output) = await Run("history", "import", "crafts.alhistory");
        Assert.That(exit, Is.Zero, output);
        Assert.That(output, Does.Contain("Inserted crafts: 2; already present: 0; enriched: 0"));
        CraftHistory restored = Snapshot(_database);
        CraftObservation restoredDetailed = restored.Crafts.Single(c => c.Identity == detailed.Identity);
        CraftObservation restoredPartial = restored.Crafts.Single(c => c.Identity == partial.Identity);
        Assert.Multiple(() =>
        {
            Assert.That(restoredDetailed, Is.EqualTo(detailed));
            Assert.That(restoredDetailed.RecordedAt.EqualsExact(RecordedAt), Is.True);
            Assert.That(restoredDetailed.Reagents, Is.EquivalentTo(detailed.Reagents));
            Assert.That(restoredDetailed.OutputEvidence, Is.EqualTo(detailed.OutputEvidence));
            Assert.That(restoredDetailed.ConfigurationEvidence, Is.EquivalentTo(detailed.ConfigurationEvidence));
            Assert.That(restoredDetailed.RecipeSchematicEvidence, Is.EqualTo(detailed.RecipeSchematicEvidence));
            Assert.That(restoredPartial.Game, Is.EqualTo(Future));
            Assert.That(restoredPartial.Reagents, Is.Empty);
            Assert.That(restoredPartial.Outputs, Is.Empty);
            Assert.That(restoredPartial.OutputsComplete, Is.Null);
            Assert.That(restoredPartial.OutputEvidence, Is.Null);
            Assert.That(restoredPartial.ConfigurationEvidence, Is.Null);
            Assert.That(restoredPartial.RecipeSchematicEvidence, Is.Null);
            Assert.That(restored.Dimensions.Items, Does.Contain(dimensions.Items.Single()));
            Assert.That(restored.Dimensions.Recipes, Is.EquivalentTo(dimensions.Recipes));
            Assert.That(restored.Dimensions.RecipeReagentSlots.Single(s => s.Game == Retail).CandidateItemIds, Is.EqualTo(new[] { 6, 9 }));
            Assert.That(File.ReadAllBytes(source), Is.EqualTo(sourceBefore));
        });

        long importedRevision;
        using (Store imported = new(_database, readOnly: true))
        {
            importedRevision = imported.GetCurrentRevision();
            Assert.That(imported.ReadChangesSince(0).History.Crafts.Select(c => c.Identity),
                Is.EquivalentTo(new[] { detailed.Identity, partial.Identity }));
        }
        (exit, output) = await Run("history", "import", _bundle);
        Assert.That(exit, Is.Zero, output);
        Assert.That(output, Does.Contain("Inserted crafts: 0; already present: 2; enriched: 0"));
        using (Store replayed = new(_database, readOnly: true))
            Assert.That(replayed.GetCurrentRevision(), Is.EqualTo(importedRevision));
        string secondBundle = Path.Combine(_directory, "restored.alhistory");
        Assert.That((await Run("history", "export", secondBundle)).Exit, Is.Zero);
        Assert.That(File.ReadAllBytes(secondBundle), Is.EqualTo(File.ReadAllBytes(_bundle)));

        // The wire order is independent of the order in which the source held its rows.
        Assert.That(Encode(restored), Is.EqualTo(Encode(new(
            restored.Crafts.Reverse().Select(c => c with
            {
                Reagents = c.Reagents?.Reverse().ToArray(),
                ConfigurationEvidence = c.ConfigurationEvidence?.Reverse().ToArray()
            }).ToArray(),
            restored.Dimensions with { Items = restored.Dimensions.Items.Reverse().ToArray() }))));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SupplementaryUnicodeKeysFollowUtf8Order(bool fromDatabase)
    {
        string[] keys = ["key", "key\uE000", "key\U00010000", "key\U00010001", "key\U00010400"];
        CraftHistory history = new(keys.Reverse().Select((key, index) =>
            Craft(key, new(Future.Project, key)) with { Reagents = [new(9, index + 1, null)] }).ToArray(),
            CraftDimensions.Empty);
        using MemoryStream archive = new();
        if (fromDatabase)
        {
            using Store store = new(_database);
            Assert.That(store.WriteBatch(history).IsSuccessful, Is.True);
            store.ReadHistorySnapshot((rows, token) => HistoryBundle.Write(archive, rows, token));
        }
        else
        {
            HistoryBundle.Write(archive, history);
        }

        archive.Position = 0;
        using VerifiedHistoryBundle verified = VerifiedHistoryBundle.Stage(archive);
        CraftObservation[] crafts = verified.ReadCrafts().ToArray();
        Assert.That(crafts.Select(c => c.Identity.Observation), Is.EqualTo(keys));
        Assert.That(crafts.Select(c => c.Reagents!.Single().AllocatedQuantity), Is.EqualTo(new long[] { 5, 4, 3, 2, 1 }));
        if (fromDatabase)
            Assert.That(verified.ReadDimensions().SelectMany(d => d.Characters).Select(c => c.Game.ProgressionTrack),
                Is.EqualTo(keys));
    }

    [Test]
    public async Task OverlappingHistoryEnrichesOnlyUnknownFactsAndKeepsExistingEvidence()
    {
        CraftObservation partial = Craft("overlap", Retail) with
        {
            Reagents = [new(9, 0, null)],
            ConfigurationEvidence = [new("source", null, "existing")]
        };
        Seed(_database, new([partial], CraftDimensions.Empty));
        CraftObservation enriched = partial with
        {
            Reagents = [new(9, 0, null, RecipeReagentType.Automatic)],
            ConfigurationEvidence = null
        };
        File.WriteAllBytes(_bundle, Encode(new([enriched, Craft("independent", Future)], CraftDimensions.Empty)));
        (int exit, string output) = await Run("history", "import", _bundle);
        Assert.That(exit, Is.Zero, output);
        Assert.That(output, Does.Contain("Inserted crafts: 1; already present: 0; enriched: 1"));
        CraftObservation merged = Snapshot(_database).Crafts.Single(c => c.Identity == partial.Identity);
        Assert.That(merged.Reagents, Is.EqualTo(enriched.Reagents));
        Assert.That(merged.ConfigurationEvidence, Is.EqualTo(partial.ConfigurationEvidence));
    }

    [TestCase("known disagreement", "RecipeId")]
    [TestCase("cross-context identity", "Game")]
    [TestCase("duplicate identity in bundle", "Duplicate identity")]
    [TestCase("incompatible combined facts", "HasResourcefulnessProc")]
    [TestCase("dimension disagreement", "MaxQuality")]
    public async Task RejectsConflictsWithoutCommittingAnyCraftsOrDimensions(string scenario, string field)
    {
        CraftObservation existing = Craft("z-collision", Retail) with { HasResourcefulnessProc = false };
        CraftDimensions existingDimensions = CraftDimensions.Empty with { Recipes = [new(Retail, 7, MaxQuality: 3)] };
        Seed(_database, new([existing], existingDimensions));
        byte[] before = Encode(Snapshot(_database));
        CraftObservation other = scenario switch
        {
            "known disagreement" => existing with { RecipeId = 8 },
            "cross-context identity" => existing with { Game = Future },
            "incompatible combined facts" => existing with { HasResourcefulnessProc = null, Reagents = [new(9, null, 1)] },
            _ => existing
        };
        List<CraftObservation> incoming = [Craft("a-disjoint", Future), other];
        if (scenario == "duplicate identity in bundle")
            incoming.Add(other);
        CraftDimensions dimensions = CraftDimensions.Empty with { Items = [new(Future, 111, "new dimension")] };
        if (scenario == "dimension disagreement")
            dimensions = dimensions with { Recipes = [new(Retail, 7, MaxQuality: 4)] };
        File.WriteAllBytes(_bundle, Encode(new(incoming, dimensions)));

        (int exit, string output) = await Run("history", "import", _bundle);
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(Regex.Replace(output, @"\s+", " "), Does.Contain(field).And.Contain("No craft or dimension changes were committed"));
        if (scenario != "dimension disagreement")
            Assert.That(output, Does.Contain(existing.Identity.ShortId));
        Assert.That(Encode(Snapshot(_database)), Is.EqualTo(before));
    }

    [TestCase("truncated", "truncated")]
    [TestCase("corrupt", "SHA-256")]
    [TestCase("bad compression", "compression method")]
    [TestCase("truncated Deflate", "Truncated Deflate")]
    [TestCase("extra compressed byte", "Trailing compressed bytes")]
    [TestCase("hidden output", "manifest length or ZIP CRC")]
    [TestCase("bad count", "Record count")]
    [TestCase("bad length", "lengths")]
    [TestCase("trailing bytes", "trailing data")]
    [TestCase("foreign", "not an Artisan Logbook history archive")]
    [TestCase("old Brotli", "not an Artisan Logbook history archive")]
    [TestCase("future version", "Unsupported history archive version")]
    [TestCase("null manifest format", "manifest.json")]
    [TestCase("null manifest datasets", "manifest.json")]
    [TestCase("null manifest dataset", "manifest inventory")]
    [TestCase("null manifest path", "manifest.json")]
    [TestCase("null manifest hash", "manifest.json")]
    [TestCase("unknown entry", "Unexpected or duplicate ZIP entry")]
    [TestCase("duplicate entry", "duplicate ZIP entry")]
    [TestCase("traversal entry", "Unexpected or duplicate ZIP entry")]
    [TestCase("symlink entry", "special file")]
    [TestCase("unknown member", "Invalid v1 history JSON")]
    [TestCase("duplicate member", "Invalid v1 history JSON")]
    [TestCase("missing nullable member", "Invalid v1 history JSON")]
    [TestCase("null nested row", "Invalid v1 history JSON")]
    [TestCase("inexact decimal", "inexact returned")]
    [TestCase("bad late dataset hash", "schematic-evidence.ndjson")]
    [TestCase("unknown parent", "Unknown craft reference")]
    [TestCase("unobserved children", "unobserved collection")]
    [TestCase("invalid empty evidence", "An evidence collection cannot be empty")]
    [TestCase("invalid canonical quantity", "nonnegative")]
    [TestCase("missing final LF", "missing final LF")]
    public async Task RejectsInvalidBundlesBeforeOpeningTheDestination(string scenario, string diagnostic)
    {
        byte[] valid = Encode(new([Craft("candidate", Retail) with { Reagents = [new(9, null, ExactReturn)] }],
            CraftDimensions.Empty));
        byte[] invalid = scenario switch
        {
            "truncated" => valid[..^1],
            "bad compression" => ReplaceByte(valid, DirectoryOffset(valid) + 10, 0xff),
            "truncated Deflate" => ResizeManifestCompressedData(valid, -1),
            "extra compressed byte" => ResizeManifestCompressedData(valid, 1),
            "trailing bytes" => [.. valid, 0],
            "foreign" => Encoding.UTF8.GetBytes("ArtisanLogbookDB = {}\n"),
            "old Brotli" => [.. "ALHISTORY\u0001"u8, .. new byte[40]],
            _ => RewriteArchive(valid, scenario)
        };
        File.WriteAllBytes(_bundle, invalid);
        if (scenario.StartsWith("null manifest", StringComparison.Ordinal))
        {
            using MemoryStream archive = new(invalid);
            Assert.That(HistoryBundle.HasCurrentVersionSignature(archive), Is.False);
        }

        (int exit, string output) = await Run("history", "import", _bundle);
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(Regex.Replace(output, @"\s+", " "), Does.Contain(diagnostic));
        Assert.That(File.Exists(_database), Is.False);
        Assert.That(File.ReadAllBytes(_bundle), Is.EqualTo(invalid));
    }

    [Test]
    public async Task LegacySavedVariablesAndUnrelatedLocalStateRemainUntouched()
    {
        string savedVariables = Path.Combine(_directory, "ArtisanLogbook_Core.lua");
        File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "v1-outcome1.lua"), savedVariables);
        byte[] savedBytes = File.ReadAllBytes(savedVariables);
        string checkpoint = ApplicationPaths.MonitoringCheckpointFile(_database);
        foreach (string path in new[] { _paths.SettingsFile, _paths.ApplicationStateDatabase, checkpoint })
            File.WriteAllText(path, "leave this file alone");

        Assert.That((await Run("import", savedVariables)).Exit, Is.Zero);
        Assert.That((await Run("history", "export", _bundle)).Exit, Is.Zero);
        var repeat = await Run("history", "import", _bundle);
        Assert.That(repeat.Exit, Is.Zero, repeat.Output);
        Assert.That(repeat.Output, Does.Contain("already present: 15; enriched: 0").And.Contain("#51"));
        Assert.That((await Run("history", "export", savedVariables)).Exit, Is.EqualTo(ExitCodes.Usage));
        Assert.That((await Run("history", "import", _bundle, "--database", savedVariables)).Exit, Is.EqualTo(ExitCodes.Failed));
        Assert.That((await Run("history", "import", savedVariables)).Exit, Is.EqualTo(ExitCodes.Rejected));

        foreach (string path in new[] { _paths.SettingsFile, _paths.ApplicationStateDatabase, checkpoint })
            Assert.That(File.ReadAllText(path), Is.EqualTo("leave this file alone"));
        Assert.That(File.ReadAllBytes(savedVariables), Is.EqualTo(savedBytes));
    }

    [Test]
    public async Task HistoryDatabaseOverrideChecksReservedPathsWithoutRequiringAnExtension()
    {
        string custom = Path.Combine(_directory, "history.sqlite3");
        Seed(custom, new([Craft("original", Retail)], CraftDimensions.Empty));
        File.WriteAllBytes(_bundle, Encode(new([Craft("incoming", Retail)], CraftDimensions.Empty)));
        (int exit, string output) = await Run("history", "import", _bundle, "--database", custom);
        Assert.That(exit, Is.Zero, output);
        Assert.That(Snapshot(custom).Crafts, Has.Count.EqualTo(2));

        foreach (string reserved in new[] { _paths.SettingsFile, _paths.ApplicationStateDatabase,
                     ApplicationPaths.MonitoringCheckpointFile(_database), _bundle })
        {
            (exit, output) = await Run("history", "import", _bundle, "--database", reserved);
            Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
            Assert.That(output, Does.Contain("Select a dedicated history database"));
            if (reserved != _bundle)
                Assert.That(File.Exists(reserved), Is.False);
        }

        string unrelated = Path.Combine(_directory, "renamed-settings");
        File.WriteAllText(unrelated, """{"unrelated":true}""");
        (exit, output) = await Run("history", "import", _bundle, "--database", unrelated);
        Assert.That(exit, Is.EqualTo(ExitCodes.Failed), output);
        Assert.That(File.ReadAllText(unrelated), Is.EqualTo("""{"unrelated":true}"""));
    }

    [TestCase("2222", "11111111111111", TestName = "CaptureForksWithDifferentSessionsSurviveExchange")]
    [TestCase("1111", "22222222222222", TestName = "CaptureForksWithDifferentObservationStampsSurviveExchange")]
    public async Task CaptureForksDeduplicateSharedHistoryButKeepDistinctCaptures(string sessionSuffix, string stamp)
    {
        string left = await ExportCaptureSnapshot("left", "1111", "11111111111111");
        string right = await ExportCaptureSnapshot("right", sessionSuffix, stamp);
        CraftObservation[] expected = Snapshot(Path.Combine(_directory, "left.duckdb")).Crafts
            .Concat(Snapshot(Path.Combine(_directory, "right.duckdb")).Crafts)
            .DistinctBy(c => c.Identity).ToArray();

        (int exit, string output) = await Run("history", "import", left);
        Assert.That(exit, Is.Zero, output);
        Assert.That(output, Does.Contain("Inserted crafts: 2; already present: 0; enriched: 0"));
        (exit, output) = await Run("history", "import", right);
        Assert.That(exit, Is.Zero, output);
        Assert.That(output, Does.Contain("Inserted crafts: 1; already present: 1; enriched: 0"));
        (exit, output) = await Run("history", "import", right);
        Assert.That(exit, Is.Zero, output);
        Assert.That(output, Does.Contain("Inserted crafts: 0; already present: 2; enriched: 0"));

        IReadOnlyList<CraftObservation> restored = Snapshot(_database).Crafts;
        CraftObservation[] forks = restored.Where(c => c.Provenance?.LocalCraftId == 2).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.EquivalentTo(expected));
            Assert.That(forks, Has.Length.EqualTo(2));
            Assert.That(forks.Select(c => c.Identity).Distinct().Count(), Is.EqualTo(2));
            Assert.That(forks.Select(c => c.Provenance!.SourceId).Distinct().Single(),
                Does.StartWith("wow-capture-v1:"));
        });
    }

    [Test]
    public async Task ReusedFullCaptureIdentityCanEnrichButCannotOverrideKnownFacts()
    {
        string partial = await ExportCaptureSnapshot("partial", "1111", "11111111111111", quantity: null);
        string complete = await ExportCaptureSnapshot("complete", "1111", "11111111111111", quantity: 3);
        string conflicting = await ExportCaptureSnapshot("conflicting", "1111", "11111111111111", quantity: 7);
        (int exit, string output) = await Run("history", "import", partial);
        Assert.That(exit, Is.Zero, output);
        CraftObservation original = Snapshot(_database).Crafts.Single(c => c.Provenance?.LocalCraftId == 2);
        Assert.That(original.Outputs, Is.Null);

        (exit, output) = await Run("history", "import", complete);
        Assert.That(exit, Is.Zero, output);
        Assert.That(output, Does.Contain("Inserted crafts: 0; already present: 1; enriched: 1"));
        CraftHistory enriched = Snapshot(_database);
        CraftObservation restored = enriched.Crafts.Single(c => c.Identity == original.Identity);
        Assert.That(restored.Outputs!.Single().Quantity, Is.EqualTo(3));
        Assert.That(restored.Provenance, Is.EqualTo(original.Provenance));

        (exit, output) = await Run("history", "import", conflicting);
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(output, Does.Contain($"Craft {original.Identity.ShortId} Outputs:")
            .And.Contain("No craft or dimension changes were committed"));
        Assert.That(Encode(Snapshot(_database)), Is.EqualTo(Encode(enriched)));
    }

    [Test]
    public async Task FailedExportDoesNotReplaceExistingFileOrLeaveTemporaryFile()
    {
        byte[] existing = Encode(CraftHistory.Empty);
        File.WriteAllBytes(_bundle, existing);
        Assert.That((await Run("history", "export", _bundle)).Exit, Is.EqualTo(ExitCodes.Failed));
        Assert.That(File.ReadAllBytes(_bundle), Is.EqualTo(existing));
        Assert.That(File.Exists(_database), Is.False);

        Assert.Throws<IOException>(() => HistoryBundleFile.WriteAtomically(_bundle, stream =>
        {
            stream.Write([1, 2, 3]);
            throw new IOException("Simulated write failure");
        }));
        Assert.That(File.ReadAllBytes(_bundle), Is.EqualTo(existing));
        Assert.That(Directory.EnumerateFiles(_directory, "*.tmp"), Is.Empty);

        Seed(_database, new([Craft("new", Retail)], CraftDimensions.Empty));
        Assert.That((await Run("history", "export", _bundle)).Exit, Is.Zero);
        Assert.That(File.ReadAllBytes(_bundle), Is.Not.EqualTo(existing));
        File.WriteAllText(_bundle, "not a bundle");
        Assert.That((await Run("history", "export", _bundle)).Exit, Is.EqualTo(ExitCodes.Failed));
        Assert.That(File.ReadAllText(_bundle), Is.EqualTo("not a bundle"));
        Assert.That(Directory.EnumerateFiles(_directory, "*.tmp"), Is.Empty);
    }

    [Test]
    public void StreamedExportUsesOneSnapshotEvenIfAnotherWriteCommitsBetweenDatasets()
    {
        using Store store = new(_database);
        CraftObservation original = Craft("initial", Retail) with { Outputs = [new(5, null, null)] };
        CraftObservation later = Craft("later", Future);
        Assert.That(store.WriteBatch(new([original], CraftDimensions.Empty)).IsSuccessful, Is.True);
        using MemoryStream archive = new();
        long count = store.ReadHistorySnapshot((rows, token) => HistoryBundle.Write(archive, rows with
        {
            Characters = BeforeConcurrentCommit(rows.Characters)
        }, token));

        archive.Position = 0;
        using VerifiedHistoryBundle verified = VerifiedHistoryBundle.Stage(archive);
        Assert.Multiple(() =>
        {
            Assert.That(count, Is.EqualTo(1));
            Assert.That(verified.ReadCrafts().Single().Outputs!.Single().Quantity, Is.Null);
            Assert.That(verified.ReadDimensions().SelectMany(d => d.Characters).Select(c => c.Game), Is.EqualTo(new[] { Retail }));
            Assert.That(store.ReadStatus().TotalCraftCount, Is.EqualTo(2));
            Assert.That(store.Read(original.Identity)!.Outputs!.Single().Quantity, Is.EqualTo(3));
        });

        IEnumerable<CharacterDimension> BeforeConcurrentCommit(IEnumerable<CharacterDimension> rows)
        {
            foreach (CharacterDimension row in rows) yield return row;
            Assert.That(Task.Run(() => store.WriteBatch(new([original with { Outputs = [new(5, null, 3)] }, later],
                CraftDimensions.Empty))).GetAwaiter().GetResult().IsSuccessful, Is.True);
        }
    }

    [Test]
    public void StreamedStringsKeepTheExistingJsonEncodingAcrossSegmentBoundaries()
    {
        string payload = new string('x', 4095) + "\U00010000" + new string('y', 4095) +
            "\n\"\\\u0001\u00e9\uD800";
        CraftObservation craft = Craft("segments", Retail) with
        {
            ConfigurationEvidence = [new("source", null, payload)]
        };
        using MemoryStream input = new(Encode(new([craft], CraftDimensions.Empty)));
        using ZipArchive archive = new(input, ZipArchiveMode.Read);
        using StreamReader reader = new(archive.GetEntry("observations/configuration-evidence.ndjson")!.Open());
        string expected = JsonSerializer.Serialize(new
        {
            identity = new { origin = craft.Identity.Origin, observation = craft.Identity.Observation },
            value = new { sourceId = "source", localKey = (long?)null, payload }
        }) + "\n";
        Assert.That(reader.ReadToEnd(), Is.EqualTo(expected));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OversizedEvidenceIsRejectedDuringSerializationWithoutAllocatingTheRecord(bool fromSnapshot)
    {
        string payload = new('\u0001', 128 * 1024 * 1024 / 6 + 1);
        CraftObservation craft = Craft("oversized", Retail) with
        {
            ConfigurationEvidence = [new("source", null, "small")]
        };
        using Store store = new(_database);
        Assert.That(store.Write(craft).IsSuccessful, Is.True);
        byte[] previous = Encode(CraftHistory.Empty);
        File.WriteAllBytes(_bundle, previous);

        long baseline = GC.GetAllocatedBytesForCurrentThread();
        InvalidDataException? error = Assert.Throws<InvalidDataException>(() =>
            HistoryBundleFile.WriteAtomically(_bundle, output =>
            {
                if (fromSnapshot)
                    store.ReadHistorySnapshot((rows, token) => HistoryBundle.Write(output, rows with
                    {
                        ConfigurationEvidence = rows.ConfigurationEvidence.Select(row =>
                            (row.Identity, row.Value with { Payload = payload }))
                    }, token));
                else
                    HistoryBundle.Write(output, new CraftHistory(
                        [craft with { ConfigurationEvidence = [new("source", null, payload)] }], CraftDimensions.Empty));
            }));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - baseline;
        TestContext.WriteLine($"Allocated while rejecting oversized evidence: {allocated:N0} bytes.");
        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("observations/configuration-evidence.ndjson").And.Contain("128 MiB"));
            Assert.That(allocated, Is.LessThan(16L * 1024 * 1024));
            Assert.That(File.ReadAllBytes(_bundle), Is.EqualTo(previous));
            Assert.That(Directory.EnumerateFiles(_directory, "*.tmp"), Is.Empty);
            Assert.That(store.Read(craft.Identity), Is.EqualTo(craft));
        });
    }

    [TestCase(0)]
    [TestCase(1)]
    public void RecordLimitCountsEncodedBytesAndExcludesTheLineTerminator(int excessBytes)
    {
        const int limit = 128 * 1024 * 1024;
        int overhead = JsonSerializer.SerializeToUtf8Bytes(new
        {
            game = new { project = 1, progressionTrack = (string?)null },
            key = Character.Key,
            name = "",
            classFile = (string?)null
        }).Length;
        int payloadBytes = limit - overhead + excessBytes;
        string name = new string('\u0001', payloadBytes / 6) + new string('x', payloadBytes % 6);
        CanonicalHistoryRows rows = new([new(Retail, Character, name)], [], [], [], [], [], [], [], [], [], [], []);
        using FileStream output = File.Create(_bundle);
        if (excessBytes != 0)
        {
            Assert.Throws<InvalidDataException>(() => HistoryBundle.Write(output, rows));
            return;
        }

        Assert.That(HistoryBundle.Write(output, rows), Is.Zero);
        output.Close();
        using FileStream input = File.OpenRead(_bundle);
        using ZipArchive archive = new(input, ZipArchiveMode.Read);
        Assert.That(archive.GetEntry("dimensions/characters.ndjson")!.Length, Is.EqualTo(limit + 1L));
    }

    [Test]
    public void LargeDatabaseRoundTripDoesNotRetainTheDatasetInManagedMemory()
    {
        const int count = 320;
        const int rowSize = 320 * 1024;
        string payload = new('x', rowSize);
        string target = Path.Combine(_directory, "target.duckdb");
        long baseline = GC.GetTotalMemory(forceFullCollection: true), largest = baseline;

        using (Store source = new(_database))
        {
            Assert.That(source.WriteStagedHistory([], Enumerable.Range(0, count).Select(i =>
                Craft($"large-{i:D6}", Retail) with { ConfigurationEvidence = [new("source", i + 1, payload)] })).InsertedCrafts,
                Is.EqualTo(count));
            using FileStream output = File.Create(_bundle);
            Assert.That(source.ReadHistorySnapshot((rows, token) => HistoryBundle.Write(output, rows with
            {
                ConfigurationEvidence = Sample(rows.ConfigurationEvidence)
            }, token)), Is.EqualTo(count));
        }

        using FileStream input = File.OpenRead(_bundle);
        using (ZipArchive archive = new(input, ZipArchiveMode.Read, leaveOpen: true))
            Assert.That(archive.GetEntry("observations/configuration-evidence.ndjson")!.Length, Is.GreaterThan(100L * 1024 * 1024));
        input.Position = 0;
        using VerifiedHistoryBundle verified = VerifiedHistoryBundle.Stage(input);
        using Store destination = new(target);
        Assert.That(new CompanionImportService(destination).ImportStagedHistory(verified.ReadDimensions(), Sample(verified.ReadCrafts()))
            .InsertedCrafts, Is.EqualTo(count));
        Assert.That(destination.ReadStatus().TotalCraftCount, Is.EqualTo(count));
        Assert.That(destination.Read(Craft("large-000319", Retail).Identity)!.ConfigurationEvidence!.Single().Payload,
            Is.EqualTo(payload));
        TestContext.WriteLine($"Managed live heap growth across streaming samples: {largest - baseline:N0} bytes.");
        Assert.That(largest - baseline, Is.LessThan(48L * 1024 * 1024));

        IEnumerable<T> Sample<T>(IEnumerable<T> rows)
        {
            int seen = 0;
            foreach (T row in rows)
            {
                if (++seen % 64 == 0) largest = Math.Max(largest, GC.GetTotalMemory(forceFullCollection: true));
                yield return row;
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LateConflictOrCancellationRollsBackCraftAndDimensionChanges(bool cancel)
    {
        using Store store = new(_database);
        CraftObservation existing = Craft("z-last", Retail);
        Assert.That(store.WriteBatch(new([existing], CraftDimensions.Empty)).IsSuccessful, Is.True);
        CraftObservation[] crafts = Enumerable.Range(0, 600).Select(i => Craft($"a-{i:D6}", Future))
            .Append(existing with { RecipeId = 8 }).ToArray();
        CraftDimensions dimensions = CraftDimensions.Empty with { Items = [new(Retail, 111, "new dimension")] };
        using MemoryStream archive = new(Encode(new(crafts, dimensions)));
        using VerifiedHistoryBundle verified = VerifiedHistoryBundle.Stage(archive);
        using CancellationTokenSource cancellation = new();
        CompanionImportService importer = new(store);
        if (cancel)
            Assert.Throws<OperationCanceledException>(() => importer.ImportStagedHistory(
                verified.ReadDimensions(), InterruptBeforeLast(), cancellation.Token));
        else
            Assert.That(importer.ImportStagedHistory(verified.ReadDimensions(), verified.ReadCrafts()).CraftConflicts.Single().Field,
                Is.EqualTo("RecipeId"));
        Assert.Multiple(() =>
        {
            Assert.That(store.ReadStatus().TotalCraftCount, Is.EqualTo(1));
            Assert.That(store.Read(existing.Identity), Is.EqualTo(existing));
            Assert.That(store.ReadDimensions().Items, Is.Empty);
        });

        IEnumerable<CraftObservation> InterruptBeforeLast()
        {
            foreach (CraftObservation craft in verified.ReadCrafts())
            {
                if (craft.Identity == existing.Identity) cancellation.Cancel();
                yield return craft;
            }
        }
    }

    [Test]
    public void CancellationDuringStreamingExportLeavesThePreviousArchive()
    {
        byte[] previous = Encode(CraftHistory.Empty);
        File.WriteAllBytes(_bundle, previous);
        using Store store = new(_database);
        Assert.That(store.Write(Craft("pending", Retail)).IsSuccessful, Is.True);
        using CancellationTokenSource cancellation = new();
        Assert.Throws<OperationCanceledException>(() => HistoryBundleFile.WriteAtomically(_bundle, output =>
            store.ReadHistorySnapshot((rows, token) => HistoryBundle.Write(output, rows with
            {
                CraftHeaders = CancelAfterFirst(rows.CraftHeaders)
            }, token), cancellation.Token), cancellation.Token));
        Assert.That(File.ReadAllBytes(_bundle), Is.EqualTo(previous));
        Assert.That(Directory.EnumerateFiles(_directory, "*.tmp"), Is.Empty);

        IEnumerable<CraftObservation> CancelAfterFirst(IEnumerable<CraftObservation> rows)
        {
            foreach (CraftObservation craft in rows) yield return craft;
            cancellation.Cancel();
        }
    }

    [Test]
    public void ReadsZip64DirectoryAndMemberDescriptor()
    {
        byte[] classic = Encode(new([Craft("zip64", Retail)], CraftDimensions.Empty));
        int directory = DirectoryOffset(classic);
        int end = classic.Length - 22;
        int central = ManifestCentralHeader(classic);
        int local = BinaryPrimitives.ReadInt32LittleEndian(classic.AsSpan(central + 42));
        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(classic.AsSpan(central + 16));
        uint compressed = BinaryPrimitives.ReadUInt32LittleEndian(classic.AsSpan(central + 20));
        uint uncompressed = BinaryPrimitives.ReadUInt32LittleEndian(classic.AsSpan(central + 24));
        classic[local + 4] = classic[central + 6] = 45;
        classic[local + 6] |= 8;
        classic[central + 8] |= 8;
        classic.AsSpan(local + 14, 12).Clear();
        classic.AsSpan(central + 20, 8).Fill(byte.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(classic.AsSpan(central + 30), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(classic.AsSpan(end + 16), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(classic.AsSpan(end + 12), uint.MaxValue);
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(classic.AsSpan(0, directory));
            writer.Write(crc);
            writer.Write((long)compressed);
            writer.Write((long)uncompressed);
            long zip64Directory = stream.Position;
            writer.Write(classic.AsSpan(directory, end - directory));
            writer.Write((ushort)1);
            writer.Write((ushort)16);
            writer.Write((long)uncompressed);
            writer.Write((long)compressed);
            long zip64End = stream.Position;
            writer.Write(0x06064b50u);
            writer.Write(44L);
            writer.Write((ushort)45);
            writer.Write((ushort)45);
            writer.Write(0L);
            writer.Write(13L);
            writer.Write(13L);
            writer.Write(zip64End - zip64Directory);
            writer.Write(zip64Directory);
            writer.Write(0x07064b50u);
            writer.Write(0u);
            writer.Write(zip64End);
            writer.Write(1u);
            writer.Write(classic.AsSpan(end));
        }
        stream.Position = 0;
        using VerifiedHistoryBundle verified = VerifiedHistoryBundle.Stage(stream);
        Assert.That(verified.ReadCrafts().Single().Identity.Observation, Is.EqualTo("zip64"));
    }

    private async Task<(int Exit, string Output)> Run(params string[] args)
    {
        TestConsole console = new();
        int exit = await CompanionCommandApp.Create(console, _paths, installationHints: []).RunAsync(args);
        return (exit, console.Output);
    }

    private async Task<string> ExportCaptureSnapshot(string name, string sessionSuffix, string stamp, int? quantity = 1)
    {
        string ledger = Path.Combine(_directory, $"{name}.lua");
        string database = Path.Combine(_directory, $"{name}.duckdb");
        string bundle = Path.Combine(_directory, $"{name}.alhistory");
        string measured = quantity is int value ? $", outputItemId = 99, outputQuantity = {value}" : "";
        File.WriteAllText(ledger, $$"""
            ArtisanLogbookDB = {
              schemaVersion = 5, schemaIdentity = "ArtisanLogbookLedger",
              captureLineage = "00000018000000000000000000000000aaaaaaaaaaaaaaaa",
              crafts = {
                { id = 1, sessionId = 1, timestamp = 1800000000, recipeId = 77,
                  captureObservation = "1-00000000000001", outputItemId = 99, outputQuantity = 1 },
                { id = 2, sessionId = 2, timestamp = 1800000000, recipeId = 77,
                  captureObservation = "2-{{stamp}}"{{measured}} }
              },
              dimensions = {
                sessions = {
                  { id = 1, key = "session-1", projectId = 1, characterDimensionId = 1,
                    captureSession = "1-00000018000000000000000000000000bbbbbbbbbbbbbbbb" },
                  { id = 2, key = "session-2", projectId = 1, characterDimensionId = 1,
                    captureSession = "2-00000018000000000000000000000000aaaaaaaabbbb{{sessionSuffix}}" }
                },
                characters = { { id = 1, key = "project:1:region:3:realm:1309:guid:Player-A" } }
              }
            }
            """);
        (int exit, string output) = await Run("import", ledger, "--database", database);
        Assert.That(exit, Is.Zero, output);
        (exit, output) = await Run("history", "export", bundle, "--database", database);
        Assert.That(exit, Is.Zero, output);
        return bundle;
    }

    private static CraftObservation Craft(string id, GameContext game) =>
        new(new("opaque:origin", id), game, RecordedAt, 7, Character);

    private static void Seed(string path, CraftHistory history)
    {
        using Store store = new(path);
        Assert.That(store.WriteBatch(history).IsSuccessful, Is.True);
    }

    private static CraftHistory Snapshot(string path)
    {
        using Store store = new(path, readOnly: true);
        return store.ReadHistory();
    }

    private static byte[] Encode(CraftHistory history)
    {
        using MemoryStream stream = new();
        HistoryBundle.Write(stream, history);
        return stream.ToArray();
    }

    private static byte[] ReplaceByte(byte[] bytes, int position, byte value)
    {
        bytes[position] = value;
        return bytes;
    }

    private static int DirectoryOffset(byte[] bundle) =>
        BinaryPrimitives.ReadInt32LittleEndian(bundle.AsSpan(bundle.Length - 6));

    private static int ManifestCentralHeader(byte[] bundle) =>
        bundle.Length - 22 - "manifest.json".Length - 46;

    private static void AdjustManifestZipSize(byte[] bundle, int adjustment, bool compressed)
    {
        int central = ManifestCentralHeader(bundle);
        int local = BinaryPrimitives.ReadInt32LittleEndian(bundle.AsSpan(central + 42));
        Span<byte> directorySize = bundle.AsSpan(central + (compressed ? 20 : 24));
        Span<byte> headerSize = bundle.AsSpan(local + (compressed ? 18 : 22));
        int size = BinaryPrimitives.ReadInt32LittleEndian(directorySize) + adjustment;
        BinaryPrimitives.WriteInt32LittleEndian(directorySize, size);
        BinaryPrimitives.WriteInt32LittleEndian(headerSize, size);
    }

    private static byte[] ResizeManifestCompressedData(byte[] bundle, int adjustment)
    {
        int directory = DirectoryOffset(bundle);
        byte[] changed = adjustment == 1 ? [.. bundle.AsSpan(0, directory), 0, .. bundle.AsSpan(directory)] :
            [.. bundle.AsSpan(0, directory - 1), .. bundle.AsSpan(directory)];
        BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(changed.Length - 6), directory + adjustment);
        AdjustManifestZipSize(changed, adjustment, compressed: true);
        return changed;
    }

    private static byte[] RewriteArchive(byte[] bundle, string scenario)
    {
        const string manifestPath = "manifest.json", craftsPath = "observations/crafts.ndjson",
            reagentsPath = "observations/reagents.ndjson";
        using MemoryStream input = new(bundle);
        using ZipArchive source = new(input, ZipArchiveMode.Read);
        Dictionary<string, string> files = source.Entries.ToDictionary(e => e.FullName, e =>
        {
            using StreamReader reader = new(e.Open());
            return reader.ReadToEnd();
        });
        JsonNode manifest = JsonNode.Parse(files[manifestPath])!;
        JsonNode craft = JsonNode.Parse(files[craftsPath])!;
        JsonNode reagent = JsonNode.Parse(files[reagentsPath])!;
        JsonNode Dataset(string name) => manifest["datasets"]!.AsArray().Single(d => (string?)d!["path"] == name)!;

        void Change(string name, string text)
        {
            files[name] = text;
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            JsonNode dataset = Dataset(name);
            dataset["uncompressedLength"] = bytes.Length;
            dataset["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        }

        switch (scenario)
        {
            case "corrupt":
                Dataset(craftsPath)["sha256"] = new string('0', 64);
                break;
            case "bad late dataset hash":
                Dataset("observations/schematic-evidence.ndjson")["sha256"] = new string('0', 64);
                break;
            case "bad count":
                Dataset(craftsPath)["recordCount"] = 2;
                break;
            case "bad length":
                Dataset(craftsPath)["uncompressedLength"] = 1;
                break;
            case "future version":
                manifest["version"] = 2;
                break;
            case "null manifest format":
                manifest["format"] = null;
                break;
            case "null manifest datasets":
                manifest["datasets"] = null;
                break;
            case "null manifest dataset":
                manifest["datasets"]![0] = null;
                break;
            case "null manifest path":
                Dataset(craftsPath)["path"] = null;
                break;
            case "null manifest hash":
                Dataset(craftsPath)["sha256"] = null;
                break;
            case "unknown member":
                craft["futureField"] = 1;
                Change(craftsPath, craft.ToJsonString() + "\n");
                break;
            case "duplicate member":
                Change(craftsPath, craft.ToJsonString().Insert(1, "\"recipeId\":7,") + "\n");
                break;
            case "missing nullable member":
                craft.AsObject().Remove("outputsComplete");
                Change(craftsPath, craft.ToJsonString() + "\n");
                break;
            case "null nested row":
                reagent["value"] = null;
                Change(reagentsPath, reagent.ToJsonString() + "\n");
                break;
            case "inexact decimal":
                reagent["value"]!["returnedQuantity"] = "0.12345678901234567890123456781";
                Change(reagentsPath, reagent.ToJsonString() + "\n");
                break;
            case "unknown parent":
                reagent["identity"]!["observation"] = "rewritten";
                Change(reagentsPath, reagent.ToJsonString() + "\n");
                break;
            case "unobserved children":
                craft["reagentsObserved"] = false;
                Change(craftsPath, craft.ToJsonString() + "\n");
                break;
            case "invalid empty evidence":
                craft["outputEvidenceObserved"] = true;
                Change(craftsPath, craft.ToJsonString() + "\n");
                break;
            case "invalid canonical quantity":
                reagent["value"]!["returnedQuantity"] = "-1";
                Change(reagentsPath, reagent.ToJsonString() + "\n");
                break;
            case "missing final LF":
                Change(craftsPath, craft.ToJsonString());
                break;
        }

        files[manifestPath] = manifest.ToJsonString() + (scenario == "hidden output" ? " " : "");
        using MemoryStream output = new();
        using (ZipArchive target = new(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string path, string text) in files)
            {
                string name = path != craftsPath ? path : scenario switch
                {
                    "unknown entry" => "observations/unknown.ndjson",
                    "traversal entry" => "observations/../crafts.ndjson",
                    "duplicate entry" => reagentsPath,
                    _ => path
                };
                ZipArchiveEntry entry = target.CreateEntry(name);
                if (path == craftsPath && scenario == "symlink entry")
                    entry.ExternalAttributes = unchecked((int)0xa0000000);
                using StreamWriter writer = new(entry.Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
        }
        byte[] changed = output.ToArray();
        if (scenario == "hidden output")
            AdjustManifestZipSize(changed, -1, compressed: false);
        return changed;
    }
}
