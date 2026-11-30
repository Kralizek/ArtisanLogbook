using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using ArtisanLogbook.Cli;
using ArtisanLogbook.History;
using ArtisanLogbook.HistoryExchange;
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
        CraftObservation partial = Craft("02-unknown", Future) with { Reagents = [], Outputs = null, InputsComplete = true };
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
            Assert.That(restoredPartial.Outputs, Is.Null);
            Assert.That(restoredPartial.OutputsComplete, Is.Null);
            Assert.That(restored.Dimensions.Items, Does.Contain(dimensions.Items.Single()));
            Assert.That(restored.Dimensions.Recipes, Is.EquivalentTo(dimensions.Recipes));
            Assert.That(restored.Dimensions.RecipeReagentSlots.Single(s => s.Game == Retail).CandidateItemIds, Is.EqualTo(new[] { 6, 9 }));
            Assert.That(File.ReadAllBytes(source), Is.EqualTo(sourceBefore));
        });

        (exit, output) = await Run("history", "import", _bundle);
        Assert.That(exit, Is.Zero, output);
        Assert.That(output, Does.Contain("Inserted crafts: 0; already present: 2; enriched: 0"));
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
        Assert.That(output, Does.Contain(field).And.Contain("No craft or dimension changes were committed"));
        if (scenario != "dimension disagreement")
            Assert.That(output, Does.Contain(existing.Identity.ShortId));
        Assert.That(Encode(Snapshot(_database)), Is.EqualTo(before));
    }

    [TestCase("truncated", "truncated")]
    [TestCase("corrupt", "SHA-256")]
    [TestCase("bad compression", "Brotli")]
    [TestCase("extra compressed bytes", "Brotli")]
    [TestCase("oversize", "lengths")]
    [TestCase("trailing bytes", "Unexpected bytes")]
    [TestCase("foreign", "not an Artisan Logbook history bundle")]
    [TestCase("future version", "Unsupported history bundle version")]
    [TestCase("unknown member", "Invalid v1 history payload")]
    [TestCase("duplicate member", "Invalid v1 history payload")]
    [TestCase("missing nullable member", "Invalid v1 history payload")]
    [TestCase("null nested row", "cannot be null")]
    [TestCase("inexact decimal", "inexact returned")]
    public async Task RejectsInvalidBundlesBeforeOpeningTheDestination(string scenario, string diagnostic)
    {
        byte[] valid = Encode(new([Craft("candidate", Retail) with { Reagents = [new(9, null, ExactReturn)] }],
            CraftDimensions.Empty));
        byte[] invalid = scenario switch
        {
            "truncated" => valid[..^1],
            "corrupt" => ReplaceByte(valid, 18, (byte)(valid[18] ^ 1)),
            "bad compression" => ReplaceByte(valid, 50, 0xff),
            "extra compressed bytes" => ChangeLength([.. valid, 0], 14, valid.Length - 49),
            "oversize" => ChangeLength(valid, 10, int.MaxValue),
            "trailing bytes" => [.. valid, 0],
            "foreign" => Encoding.UTF8.GetBytes("ArtisanLogbookDB = {}\n"),
            "future version" => ReplaceByte(valid, 9, 2),
            _ => ChangeJson(valid, scenario)
        };
        File.WriteAllBytes(_bundle, invalid);

        (int exit, string output) = await Run("history", "import", _bundle);
        Assert.That(exit, Is.EqualTo(ExitCodes.Rejected), output);
        Assert.That(output, Does.Contain(diagnostic));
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

    private static byte[] ChangeLength(byte[] bytes, int position, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(position), value);
        return bytes;
    }

    private static byte[] ChangeJson(byte[] bundle, string scenario)
    {
        using MemoryStream input = new(bundle, 50, bundle.Length - 50);
        using BrotliStream decompress = new(input, CompressionMode.Decompress);
        JsonNode json = JsonNode.Parse(decompress)!;
        JsonObject craft = json["crafts"]![0]!.AsObject();
        switch (scenario)
        {
            case "unknown member":
                craft.Add("futureField", 1);
                break;
            case "missing nullable member":
                craft.Remove("outputsComplete");
                break;
            case "null nested row":
                craft["reagents"]![0] = null;
                break;
            case "inexact decimal":
                craft["reagents"]![0]!["returnedQuantity"] = "0.12345678901234567890123456781";
                break;
        }

        string text = json.ToJsonString();
        if (scenario == "duplicate member")
            text = text.Insert(1, "\"crafts\":[],");
        byte[] payload = Encoding.UTF8.GetBytes(text);
        using MemoryStream output = new();
        output.Write(new byte[50]);
        using (BrotliStream compress = new(output, CompressionMode.Compress, leaveOpen: true))
            compress.Write(payload);
        byte[] rebuilt = output.ToArray();
        "ALHISTORY\u0001"u8.CopyTo(rebuilt);
        ChangeLength(rebuilt, 10, payload.Length);
        ChangeLength(rebuilt, 14, rebuilt.Length - 50);
        SHA256.HashData(payload, rebuilt.AsSpan(18, 32));
        return rebuilt;
    }
}
