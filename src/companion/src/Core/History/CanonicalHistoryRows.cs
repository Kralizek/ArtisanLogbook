namespace ArtisanLogbook.History;

/// <summary>
/// Independent sequences from one canonical history snapshot or subset. The five craft
/// collections on a header are null or empty to indicate whether the corresponding
/// dataset was observed; their values are carried in the associated sequences.
/// </summary>
public sealed record CanonicalHistoryRows(
    IEnumerable<CharacterDimension> Characters,
    IEnumerable<RecipeDimension> Recipes,
    IEnumerable<ProfessionDimension> Professions,
    IEnumerable<ItemDimension> Items,
    IEnumerable<ExpansionDimension> Expansions,
    IEnumerable<RecipeReagentSlot> ReagentSlots,
    IEnumerable<CraftObservation> CraftHeaders,
    IEnumerable<(CraftIdentity Identity, CraftReagent Value)> Reagents,
    IEnumerable<(CraftIdentity Identity, CraftOutput Value)> Outputs,
    IEnumerable<(CraftIdentity Identity, CraftOutputEvidence Value)> OutputEvidence,
    IEnumerable<(CraftIdentity Identity, CraftConfigurationEvidence Value)> ConfigurationEvidence,
    IEnumerable<(CraftIdentity Identity, CraftRecipeSchematicEvidence Value)> SchematicEvidence);
