using System.Globalization;
using System.Text.Json;

using ArtisanLogbook.History;

namespace ArtisanLogbook.HistoryExchange;

// Keep the v1 wire schema independent of future changes to Core records and derived properties.
internal sealed record HistoryPayloadV1(HistoryPayloadV1.Craft[] Crafts, HistoryPayloadV1.DimensionRows Dimensions)
{
    internal sealed record Game(int Project, string? ProgressionTrack)
    {
        internal static Game From(GameContext game) => new((int)game.Project, game.ProgressionTrack);
        internal GameContext ToModel() => new((GameProject)Project, ProgressionTrack);
    }

    internal sealed record Identity(string Origin, string Observation);
    internal sealed record Provenance(string SourceId, long? LocalCraftId, long? GameOperationId,
        long? LocalRequestId, string? SourceSessionId, string? ResourcefulnessEvidence)
    {
        internal static Provenance? From(CraftProvenance? p) => p is null ? null :
            new(p.SourceId, p.LocalCraftId, p.GameOperationId, p.LocalRequestId, p.SourceSessionId, p.ResourcefulnessEvidence);

        internal CraftProvenance ToModel() =>
            new(SourceId, LocalCraftId, GameOperationId, LocalRequestId, SourceSessionId, ResourcefulnessEvidence);
    }

    internal sealed record Reagent(int ItemId, long? AllocatedQuantity, string? ReturnedQuantity, string? Role)
    {
        internal static Reagent From(CraftReagent r) =>
            new(r.ItemId, r.AllocatedQuantity, r.ReturnedQuantity is decimal value ? DecimalText(value) : null, RoleText(r.Role));

        internal CraftReagent ToModel() => new(ItemId, AllocatedQuantity, ReadDecimal(ReturnedQuantity), ReadRole(Role));
    }

    internal sealed record Output(int ItemId, int? Quality, long? Quantity)
    {
        internal static Output From(CraftOutput o) => new(o.ItemId, o.Quality, o.Quantity);
        internal CraftOutput ToModel() => new(ItemId, Quality, Quantity);
    }

    internal sealed record Measurements(int? MulticraftBonus, int? ConcentrationSpent, int? ConcentrationCurrencyId,
        bool? HasIngenuityProc, int? IngenuityRefund)
    {
        internal static Measurements From(CraftResultMeasurements m) =>
            new(m.MulticraftBonus, m.ConcentrationSpent, m.ConcentrationCurrencyId, m.HasIngenuityProc, m.IngenuityRefund);

        internal CraftResultMeasurements ToModel() =>
            new(MulticraftBonus, ConcentrationSpent, ConcentrationCurrencyId, HasIngenuityProc, IngenuityRefund);
    }

    internal sealed record Callback(Output Output, string ObservedAt, Measurements Measurements, Reagent[] Returns,
        int? ItemLevel, bool QuantityAmbiguous, long? LegacyCraftId)
    {
        internal static Callback From(CraftOutputObservation c) => new(Output.From(c.Output), Timestamp(c.ObservedAt),
            Measurements.From(c.Measurements), c.Returns.OrderBy(r => r.ItemId).Select(Reagent.From).ToArray(),
            c.ItemLevel, c.QuantityAmbiguous, c.LegacyCraftId);

        internal CraftOutputObservation ToModel() => new(Output.ToModel(), ReadTimestamp(ObservedAt), Measurements.ToModel(),
            Map(Returns, r => r.ToModel()), ItemLevel, QuantityAmbiguous, LegacyCraftId);
    }

    internal sealed record CallbackEvidence(string SourceId, Callback[] Callbacks, bool? Complete)
    {
        internal static CallbackEvidence From(CraftOutputEvidence e) =>
            new(e.SourceId, e.Callbacks.Select(Callback.From).ToArray(), e.Complete);

        internal CraftOutputEvidence ToModel() => new(SourceId, Map(Callbacks, c => c.ToModel()), Complete);
    }

    internal sealed record Configuration(string SourceId, long? LocalKey, string Payload);
    internal sealed record Schematic(string SourceId, string Payload);

    internal sealed record Craft(Identity Identity, Game Game, string RecordedAt, int? RecipeId, string CharacterKey,
        int? ProfessionId, string? ProfessionExpansionKey, int? ConcentrationSpent, int? IngenuityRefund,
        int? ConcentrationCurrencyId, bool? HasIngenuityProc, bool? HasResourcefulnessProc, int? MulticraftBonus,
        Reagent[]? Reagents, Output[]? Outputs, Provenance? Provenance, bool? InputsComplete,
        bool? ResourcefulnessComplete, bool? OutputsComplete, CallbackEvidence[]? OutputEvidence,
        Configuration[]? ConfigurationEvidence, Schematic[]? RecipeSchematicEvidence)
    {
        internal static Craft From(CraftObservation c, JsonSerializerOptions json) =>
            new(new(c.Identity.Origin, c.Identity.Observation), Game.From(c.Game), Timestamp(c.RecordedAt), c.RecipeId,
                c.Character.Key, c.ProfessionId, c.ProfessionExpansionKey, c.ConcentrationSpent, c.IngenuityRefund,
                c.ConcentrationCurrencyId, c.HasIngenuityProc, c.HasResourcefulnessProc, c.MulticraftBonus,
                c.Reagents?.OrderBy(r => r.ItemId).Select(Reagent.From).ToArray(),
                c.Outputs?.OrderBy(o => o.ItemId).ThenBy(o => o.Quality).Select(Output.From).ToArray(),
                Provenance.From(c.Provenance), c.InputsComplete, c.ResourcefulnessComplete, c.OutputsComplete,
                OrderEvidence(c.OutputEvidence?.Select(CallbackEvidence.From), json),
                OrderEvidence(c.ConfigurationEvidence?.Select(e => new Configuration(e.SourceId, e.LocalKey, e.Payload)), json),
                OrderEvidence(c.RecipeSchematicEvidence?.Select(e => new Schematic(e.SourceId, e.Payload)), json));

        internal CraftObservation ToModel() =>
            new(new(Identity.Origin, Identity.Observation), Game.ToModel(), ReadTimestamp(RecordedAt), RecipeId,
                new(CharacterKey), ProfessionId, ProfessionExpansionKey, ConcentrationSpent, IngenuityRefund,
                ConcentrationCurrencyId, HasIngenuityProc, HasResourcefulnessProc, MulticraftBonus,
                Reagents is null ? null : Map(Reagents, r => r.ToModel()),
                Outputs is null ? null : Map(Outputs, o => o.ToModel()), Provenance?.ToModel(),
                InputsComplete, ResourcefulnessComplete, OutputsComplete,
                OutputEvidence is null ? null : Map(OutputEvidence, e => e.ToModel()),
                ConfigurationEvidence is null ? null : Map(ConfigurationEvidence, e => new CraftConfigurationEvidence(e.SourceId, e.LocalKey, e.Payload)),
                RecipeSchematicEvidence is null ? null : Map(RecipeSchematicEvidence, e => new CraftRecipeSchematicEvidence(e.SourceId, e.Payload)));
    }

    internal sealed record Character(Game Game, string Key, string? Name, string? ClassFile);
    internal sealed record Recipe(Game Game, int Id, string? Name, int? ProfessionId, string? ProfessionExpansionKey, int? MaxQuality);
    internal sealed record Profession(Game Game, int Id, string? Name, int? ParentId);
    internal sealed record Item(Game Game, int Id, string? Name, int? Quality);
    internal sealed record Expansion(Game Game, string Key, string? Name);
    internal sealed record Slot(Game Game, int RecipeId, string? DataSlotType, int DataSlotIndex,
        int? SlotIndex, string? ReagentType, bool? IsRequired, int? RequiredQuantity, int[]? CandidateItemIds);

    internal sealed record DimensionRows(Character[] Characters, Recipe[] Recipes, Profession[] Professions, Item[] Items,
        Expansion[] Expansions, Slot[] RecipeReagentSlots)
    {
        internal static DimensionRows From(CraftDimensions d) => new(
            ByGame(d.Characters, c => c.Game).ThenBy(c => c.Identity.Key, StringComparer.Ordinal)
                .Select(c => new Character(Game.From(c.Game), c.Identity.Key, c.Name, c.ClassFile)).ToArray(),
            ByGame(d.Recipes, r => r.Game).ThenBy(r => r.Id)
                .Select(r => new Recipe(Game.From(r.Game), r.Id, r.Name, r.ProfessionId, r.ProfessionExpansionKey, r.MaxQuality)).ToArray(),
            ByGame(d.Professions, p => p.Game).ThenBy(p => p.Id)
                .Select(p => new Profession(Game.From(p.Game), p.Id, p.Name, p.ParentId)).ToArray(),
            ByGame(d.Items, i => i.Game).ThenBy(i => i.Id)
                .Select(i => new Item(Game.From(i.Game), i.Id, i.Name, i.Quality)).ToArray(),
            ByGame(d.Expansions, e => e.Game).ThenBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => new Expansion(Game.From(e.Game), e.Key, e.Name)).ToArray(),
            ByGame(d.RecipeReagentSlots, s => s.Game).ThenBy(s => s.RecipeId)
                .ThenBy(s => SlotTypeText(s.DataSlotType), StringComparer.Ordinal).ThenBy(s => s.DataSlotIndex)
                .Select(s => new Slot(Game.From(s.Game), s.RecipeId, SlotTypeText(s.DataSlotType), s.DataSlotIndex,
                    s.SlotIndex, RoleText(s.ReagentType), s.IsRequired, s.RequiredQuantity, s.CandidateItemIds?.Order().ToArray())).ToArray());

        internal CraftDimensions ToModel() => new(
            Map(Characters, c => new CharacterDimension(c.Game.ToModel(), new(c.Key), c.Name, c.ClassFile)),
            Map(Recipes, r => new RecipeDimension(r.Game.ToModel(), r.Id, r.Name, r.ProfessionId, r.ProfessionExpansionKey, r.MaxQuality)),
            Map(Professions, p => new ProfessionDimension(p.Game.ToModel(), p.Id, p.Name, p.ParentId)),
            Map(Items, i => new ItemDimension(i.Game.ToModel(), i.Id, i.Name, i.Quality)),
            Map(Expansions, e => new ExpansionDimension(e.Game.ToModel(), e.Key, e.Name)))
        {
            RecipeReagentSlots = Map(RecipeReagentSlots, s => new RecipeReagentSlot(s.Game.ToModel(), s.RecipeId,
                ReadSlotType(s.DataSlotType), s.DataSlotIndex, s.SlotIndex, ReadRole(s.ReagentType),
                s.IsRequired, s.RequiredQuantity, s.CandidateItemIds))
        };
    }

    internal static HistoryPayloadV1 From(CraftHistory h, JsonSerializerOptions json) =>
        new(h.Crafts.OrderBy(c => c.Identity.Origin, StringComparer.Ordinal)
            .ThenBy(c => c.Identity.Observation, StringComparer.Ordinal).Select(c => Craft.From(c, json)).ToArray(),
            DimensionRows.From(h.Dimensions));

    internal CraftHistory ToHistory() => new(Map(Crafts, c => c.ToModel()), Dimensions.ToModel());

    private static TResult[] Map<T, TResult>(T[] items, Func<T, TResult> map) where T : class =>
        items.Select(item => map(item ?? throw new JsonException($"A {typeof(T).Name} array element cannot be null."))).ToArray();

    private static IOrderedEnumerable<T> ByGame<T>(IEnumerable<T> rows, Func<T, GameContext> game) =>
        rows.OrderBy(r => (int)game(r).Project).ThenBy(r => game(r).ProgressionTrack, StringComparer.Ordinal);

    private static T[]? OrderEvidence<T>(IEnumerable<T>? rows, JsonSerializerOptions json) =>
        rows?.OrderBy(r => JsonSerializer.Serialize(r, json), StringComparer.Ordinal).ToArray();

    private static string Timestamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ReadTimestamp(string value) =>
        DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset timestamp) &&
        Timestamp(timestamp) == value ? timestamp : throw new JsonException("Invalid round-trip timestamp.");

    private static string DecimalText(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    private static decimal? ReadDecimal(string? text)
    {
        if (text is null) return null;
        if (decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out decimal value) && DecimalText(value) == text)
            return value;
        throw new JsonException("Invalid or inexact returned quantity.");
    }

    private static string? RoleText(RecipeReagentType? role) => role switch
    {
        null => null,
        RecipeReagentType.Modifying => "modifying",
        RecipeReagentType.Basic => "basic",
        RecipeReagentType.Finishing => "finishing",
        RecipeReagentType.Automatic => "automatic",
        _ => throw new InvalidDataException("Unsupported reagent role.")
    };

    private static RecipeReagentType? ReadRole(string? role) => role switch
    {
        null => null,
        "modifying" => RecipeReagentType.Modifying,
        "basic" => RecipeReagentType.Basic,
        "finishing" => RecipeReagentType.Finishing,
        "automatic" => RecipeReagentType.Automatic,
        _ => throw new JsonException("Unsupported reagent role.")
    };

    private static string? SlotTypeText(RecipeReagentDataSlotType? type) => type switch
    {
        null => null,
        RecipeReagentDataSlotType.Reagent => "reagent",
        RecipeReagentDataSlotType.ModifiedReagent => "modifiedReagent",
        _ => throw new InvalidDataException("Unsupported data-slot type.")
    };

    private static RecipeReagentDataSlotType? ReadSlotType(string? type) => type switch
    {
        null => null,
        "reagent" => RecipeReagentDataSlotType.Reagent,
        "modifiedReagent" => RecipeReagentDataSlotType.ModifiedReagent,
        _ => throw new JsonException("Unsupported data-slot type.")
    };
}
