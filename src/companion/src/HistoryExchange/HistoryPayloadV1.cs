using System.Globalization;
using System.Text.Json;

using ArtisanLogbook.History;

namespace ArtisanLogbook.HistoryExchange;

// Keep the v1 wire schema independent of future changes to Core records and derived properties.
internal static class HistoryPayloadV1
{
    internal sealed record Game(int Project, string? ProgressionTrack)
    {
        internal static Game From(GameContext game) => new((int)game.Project, game.ProgressionTrack);
        internal GameContext ToModel() => new((GameProject)Project, ProgressionTrack);
    }

    internal sealed record Identity(string Origin, string Observation)
    {
        internal static Identity From(CraftIdentity identity) => new(identity.Origin, identity.Observation);
        internal CraftIdentity ToModel() => new(Origin, Observation);
    }

    internal sealed record Association<T>(Identity Identity, T Value) where T : class;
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
        bool ReagentsObserved, bool OutputsObserved, Provenance? Provenance, bool? InputsComplete,
        bool? ResourcefulnessComplete, bool? OutputsComplete, bool OutputEvidenceObserved,
        bool ConfigurationEvidenceObserved, bool SchematicEvidenceObserved)
    {
        internal static Craft From(CraftObservation c) =>
            new(Identity.From(c.Identity), Game.From(c.Game), Timestamp(c.RecordedAt), c.RecipeId,
                c.Character.Key, c.ProfessionId, c.ProfessionExpansionKey, c.ConcentrationSpent, c.IngenuityRefund,
                c.ConcentrationCurrencyId, c.HasIngenuityProc, c.HasResourcefulnessProc, c.MulticraftBonus,
                c.Reagents is not null, c.Outputs is not null,
                Provenance.From(c.Provenance), c.InputsComplete, c.ResourcefulnessComplete, c.OutputsComplete,
                c.OutputEvidence is not null, c.ConfigurationEvidence is not null, c.RecipeSchematicEvidence is not null);

        internal CraftObservation ToModel(CraftIdentity identity, IReadOnlyList<CraftReagent>? reagents,
            IReadOnlyList<CraftOutput>? outputs, IReadOnlyList<CraftOutputEvidence>? outputEvidence,
            IReadOnlyList<CraftConfigurationEvidence>? configuration, IReadOnlyList<CraftRecipeSchematicEvidence>? schematic) =>
            new(identity, Game.ToModel(), ReadTimestamp(RecordedAt), RecipeId,
                new(CharacterKey), ProfessionId, ProfessionExpansionKey, ConcentrationSpent, IngenuityRefund,
                ConcentrationCurrencyId, HasIngenuityProc, HasResourcefulnessProc, MulticraftBonus,
                reagents, outputs, Provenance?.ToModel(), InputsComplete, ResourcefulnessComplete, OutputsComplete,
                outputEvidence, configuration, schematic);
    }

    internal sealed record Character(Game Game, string Key, string? Name, string? ClassFile);
    internal sealed record Recipe(Game Game, int Id, string? Name, int? ProfessionId, string? ProfessionExpansionKey, int? MaxQuality);
    internal sealed record Profession(Game Game, int Id, string? Name, int? ParentId);
    internal sealed record Item(Game Game, int Id, string? Name, int? Quality);
    internal sealed record Expansion(Game Game, string Key, string? Name);
    internal sealed record Slot(Game Game, int RecipeId, string? DataSlotType, int DataSlotIndex,
        int? SlotIndex, string? ReagentType, bool? IsRequired, int? RequiredQuantity, int[]? CandidateItemIds);

    internal static Slot From(RecipeReagentSlot s) => new(Game.From(s.Game), s.RecipeId, SlotTypeText(s.DataSlotType),
        s.DataSlotIndex, s.SlotIndex, RoleText(s.ReagentType), s.IsRequired, s.RequiredQuantity, s.CandidateItemIds?.Order().ToArray());

    internal static RecipeReagentSlot ToModel(Slot s) => new(s.Game.ToModel(), s.RecipeId, ReadSlotType(s.DataSlotType),
        s.DataSlotIndex, s.SlotIndex, ReadRole(s.ReagentType), s.IsRequired, s.RequiredQuantity, s.CandidateItemIds);

    private static TResult[] Map<T, TResult>(T[] items, Func<T, TResult> map) where T : class =>
        items.Select(item => map(item ?? throw new JsonException($"A {typeof(T).Name} array element cannot be null."))).ToArray();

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

    internal static RecipeReagentDataSlotType? ReadSlotType(string? type) => type switch
    {
        null => null,
        "reagent" => RecipeReagentDataSlotType.Reagent,
        "modifiedReagent" => RecipeReagentDataSlotType.ModifiedReagent,
        _ => throw new JsonException("Unsupported data-slot type.")
    };
}
