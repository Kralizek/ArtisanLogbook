using System.Data.Common;
using System.Globalization;
using System.Text.Json;

using ArtisanLogbook.History;

using Dapper;

using DuckDB.NET.Data;

namespace ArtisanLogbook.HistoryStore;

public sealed record StagedHistoryWriteResult(
    long InsertedCrafts, long AlreadyPresentCrafts, long EnrichedCrafts, long InsertedDimensions, long EnrichedDimensions,
    IReadOnlyList<HistoryValidationError> ValidationErrors, IReadOnlyList<HistoryConflict> CraftConflicts,
    IReadOnlyList<DimensionConflict> DimensionConflicts)
{
    public bool IsSuccessful => ValidationErrors.Count == 0 && CraftConflicts.Count == 0 && DimensionConflicts.Count == 0;
}

public sealed partial class HistoryStore
{
    /// <summary>
    /// Reconciles verified, unique staged observations and repeatable dimension batches in one transaction.
    /// Only summary counts and the first rejected record's diagnostics are retained.
    /// </summary>
    public StagedHistoryWriteResult WriteStagedHistory(IEnumerable<CraftDimensions> dimensions,
        IEnumerable<CraftObservation> crafts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dimensions);
        ArgumentNullException.ThrowIfNull(crafts);
        using Operation operation = AdmitOperation(cancellationToken);
        CancellationToken token = operation.Token;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            ThrowIfReadOnly();
            using DbTransaction transaction = _writerConnection.BeginTransaction();
            long insertedDimensions = 0, enrichedDimensions = 0, inserted = 0, present = 0, enriched = 0;

            foreach (CraftDimensions batch in dimensions)
            {
                token.ThrowIfCancellationRequested();
                var (merge, added, changed) = MergeDimensions(MatchingDimensions(transaction, batch), batch,
                    transaction, ensureReferences: false);
                if (!merge.IsSuccessful)
                    return new(0, 0, 0, 0, 0, merge.ValidationErrors ?? [], merge.CraftConflicts, merge.DimensionConflicts);
                insertedDimensions += added;
                enrichedDimensions += changed;
            }

            // Do not let a placeholder created by this import mask an explicit dimension insertion.
            foreach (CraftDimensions batch in dimensions)
            {
                token.ThrowIfCancellationRequested();
                EnsureDimensionReferences(batch, transaction);
            }

            foreach (CraftObservation observation in crafts)
            {
                token.ThrowIfCancellationRequested();
                IReadOnlyList<HistoryValidationError> errors = HistoryValidator.Validate([observation]);
                if (errors.Count != 0)
                    return new(0, 0, 0, 0, 0, errors, [], []);
                CraftWriteResult result = WriteObservation(observation, transaction);
                switch (result.Status)
                {
                    case CraftWriteStatus.Inserted: inserted++; break;
                    case CraftWriteStatus.AlreadyPresent: present++; break;
                    case CraftWriteStatus.Enriched: enriched++; break;
                    case CraftWriteStatus.Conflict:
                        return new(0, 0, 0, 0, 0, [], result.Conflicts, []);
                    case CraftWriteStatus.Invalid:
                        return new(0, 0, 0, 0, 0, result.ValidationErrors, [], []);
                    default: throw new InvalidOperationException($"Unexpected craft write status: {result.Status}.");
                }
            }

            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return new(inserted, present, enriched, insertedDimensions, enrichedDimensions, [], [], []);
        }
    }

    /// <summary>
    /// Consumes ordered canonical rows in one snapshot. Enumerate the sequences one at a time,
    /// inside the callback; neither the sequences nor their readers outlive the snapshot.
    /// </summary>
    public T ReadHistorySnapshot<T>(Func<CanonicalHistoryRows, CancellationToken, T> consume,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consume);
        return ReadSnapshot((transaction, token) =>
        {
            // Fix the snapshot before handing control to the consumer, even for an empty history.
            _ = ReadStoredSchemaVersion(transaction, token);
            OnReadCheckpoint("HistorySnapshot", transaction, token);
            return consume(new(
                HistoryDimensions(transaction, token, CharacterRows),
                HistoryDimensions(transaction, token, RecipeRows),
                HistoryDimensions(transaction, token, ProfessionRows),
                HistoryDimensions(transaction, token, ItemRows),
                HistoryDimensions(transaction, token, ExpansionRows),
                HistoryDimensions(transaction, token, SlotRows),
                StreamRows<CraftRow>(transaction, token, CraftHeaderSql + """
                    CASE WHEN Craft.OutputEvidenceJson IS NOT NULL THEN '[]' END AS OutputEvidenceJson,
                    CASE WHEN Craft.ConfigurationEvidenceJson IS NOT NULL THEN '[]' END AS ConfigurationEvidenceJson,
                    Craft.EvidenceFormatVersion,
                    CASE WHEN Craft.RecipeSchematicEvidenceJson IS NOT NULL THEN '[]' END AS RecipeSchematicEvidenceJson
                    """ + "\n" + CraftReadFrom + "\n" + IdentityOrder)
                    .Select(row => MaterializeObservation(row, new(row.IdentityOrigin, row.IdentityObservation), [], [])),
                StreamRows<(string Origin, string Observation, int ItemId, long? Allocated, string? Returned, short? Role)>(
                    transaction, token, """
                    SELECT IdentityOrigin, IdentityObservation, ItemId, AllocatedQuantity, ReturnedQuantity, Role
                    FROM CraftReagent JOIN CraftIdentity USING (CraftKey)
                    """ + "\n" + IdentityOrder + ", ItemId")
                    .Select(row => (new CraftIdentity(row.Origin, row.Observation), new CraftReagent(row.ItemId, row.Allocated,
                        row.Returned is null ? null : decimal.Parse(row.Returned, NumberStyles.Number, CultureInfo.InvariantCulture),
                        row.Role is short role ? EnumValue<RecipeReagentType>(role, nameof(RecipeReagentType)) : null))),
                StreamRows<(string Origin, string Observation, int ItemId, int? Quality, long? Quantity)>(
                    transaction, token, """
                    SELECT IdentityOrigin, IdentityObservation, ItemId, Quality, Quantity
                    FROM CraftOutput JOIN CraftIdentity USING (CraftKey)
                    """ + "\n" + IdentityOrder + ", ItemId, QualityKey")
                    .Select(row => (new CraftIdentity(row.Origin, row.Observation), new CraftOutput(row.ItemId, row.Quality, row.Quantity))),
                EvidenceRows<CraftOutputEvidence>(transaction, token, "OutputEvidenceJson"),
                EvidenceRows<CraftConfigurationEvidence>(transaction, token, "ConfigurationEvidenceJson"),
                EvidenceRows<CraftRecipeSchematicEvidence>(transaction, token, "RecipeSchematicEvidenceJson")), token);
        }, cancellationToken);
    }

    private const string IdentityOrder = "ORDER BY CraftIdentity.IdentityOrigin, CraftIdentity.IdentityObservation";

    private static IEnumerable<(CraftIdentity, T)> EvidenceRows<T>(DbTransaction transaction, CancellationToken token, string column)
    {
        foreach (var (origin, observation, json) in StreamRows<(string, string, string)>(transaction, token, $"""
            SELECT IdentityOrigin, IdentityObservation, {column}
            FROM Craft JOIN CraftIdentity USING (CraftKey)
            WHERE {column} IS NOT NULL
            {IdentityOrder}
            """))
        {
            CraftIdentity identity = new(origin, observation);
            foreach (T evidence in Deserialize<T[]>(json) ?? throw new InvalidDataException("Invalid stored craft evidence."))
                yield return (identity, evidence);
        }
    }

    private static IEnumerable<T> StreamRows<T>(DbTransaction transaction, CancellationToken token, string sql)
    {
        token.ThrowIfCancellationRequested();
        using DuckDBCommand command = (DuckDBCommand)transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.UseStreamingMode = true;
        using DbDataReader reader = Cancelable(command.ExecuteReader, token);
        Func<DbDataReader, T> parse = reader.GetRowParser<T>();
        while (Cancelable(reader.Read, token))
        {
            token.ThrowIfCancellationRequested();
            yield return parse(reader);
        }
    }

    private static T Cancelable<T>(Func<T> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return read(); }
        catch (DuckDBException exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException("History read was interrupted.", exception, token);
        }
    }

    private sealed record DimensionRows<T>(string Table, string Key, string Columns, Func<ExchangeDimensionRow, GameContext, T> Map,
        string? AdditionalKeys = null);

    private sealed class ExchangeDimensionRow : RecipeSlotRow
    {
        public int ProjectId { get; set; }
        public string? ProgressionTrack { get; set; }
        public string? TextKey { get; set; }
        public int NumericKey { get; set; }
        public string? Name { get; set; }
        public string? TextValue { get; set; }
        public int? NumberValue { get; set; }
        public int? MaxQuality { get; set; }
    }

    private static readonly DimensionRows<CharacterDimension> CharacterRows = new("Character", "IdentityKey",
        "d.IdentityKey AS TextKey, d.Name, d.ClassFile AS TextValue",
        (row, game) => new(game, new(row.TextKey!), row.Name, row.TextValue));
    private static readonly DimensionRows<RecipeDimension> RecipeRows = new("Recipe", "RecipeId",
        "d.RecipeId AS NumericKey, d.Name, d.ProfessionId AS NumberValue, d.ProfessionExpansionKey AS TextValue, d.MaxQuality",
        (row, game) => new(game, row.NumericKey, row.Name, row.NumberValue, row.TextValue, row.MaxQuality));
    private static readonly DimensionRows<ProfessionDimension> ProfessionRows = new("Profession", "ProfessionId",
        "d.ProfessionId AS NumericKey, d.Name, d.ParentId AS NumberValue",
        (row, game) => new(game, row.NumericKey, row.Name, row.NumberValue));
    private static readonly DimensionRows<ItemDimension> ItemRows = new("Item", "ItemId",
        "d.ItemId AS NumericKey, d.Name, d.Quality AS NumberValue",
        (row, game) => new(game, row.NumericKey, row.Name, row.NumberValue));
    private static readonly DimensionRows<ExpansionDimension> ExpansionRows = new("Expansion", "ExpansionKey",
        "d.ExpansionKey AS TextKey, d.Name", (row, game) => new(game, row.TextKey!, row.Name));
    private static readonly DimensionRows<RecipeReagentSlot> SlotRows = new("RecipeReagent", "RecipeId",
        "d.RecipeId, d.DataSlotTypeKey, d.DataSlotIndex, d.SlotIndex, d.ReagentType, d.IsRequired, d.RequiredQuantity, d.CandidateItemIdsJson",
        (row, game) => MaterializeSlot(row, game), ", d.DataSlotTypeKey, d.DataSlotIndex");

    private static RecipeReagentSlot MaterializeSlot(RecipeSlotRow row, GameContext game) => new(game,
        row.RecipeId, row.DataSlotTypeKey == UnknownDataSlotType ? null :
            EnumValue<RecipeReagentDataSlotType>(row.DataSlotTypeKey - 1, "data-slot type"),
        row.DataSlotIndex, row.SlotIndex,
        row.ReagentType is short type ? EnumValue<RecipeReagentType>(type, nameof(RecipeReagentType)) : null,
        row.IsRequired, row.RequiredQuantity, row.CandidateItemIdsJson is null ? null :
            JsonSerializer.Deserialize<int[]>(row.CandidateItemIdsJson, JsonOptions) ??
            throw new InvalidDataException("Recipe reagent candidate IDs are invalid JSON."));

    private static string DimensionSelect<T>(DimensionRows<T> rows) =>
        $"SELECT g.ProjectId, g.ProgressionTrack, {rows.Columns} FROM {rows.Table} d JOIN GameContext g USING (ContextKey)";

    private static IEnumerable<T> HistoryDimensions<T>(DbTransaction transaction, CancellationToken token, DimensionRows<T> rows) =>
        StreamRows<ExchangeDimensionRow>(transaction, token, DimensionSelect(rows) +
            $" ORDER BY g.ProjectId, g.ProgressionTrack NULLS FIRST, d.{rows.Key}{rows.AdditionalKeys}")
            .Select(row => rows.Map(row, new((GameProject)row.ProjectId, row.ProgressionTrack)));

    private static IReadOnlyList<T> MatchingDimension<T>(DbTransaction transaction, DimensionRows<T> rows,
        GameContext game, object key, int? slotType = null, int? slotIndex = null)
    {
        string filter = slotType is null ? "" : " AND d.DataSlotTypeKey = $slotType AND d.DataSlotIndex = $slotIndex";
        ExchangeDimensionRow? row = transaction.Connection!.QuerySingleOrDefault<ExchangeDimensionRow>(DimensionSelect(rows) +
            $" WHERE d.ContextKey = $context AND d.{rows.Key} = $key{filter}",
            new { context = ContextKey(game), key, slotType, slotIndex }, transaction);
        return row is null ? [] : [rows.Map(row, game)];
    }

    private static CraftDimensions MatchingDimensions(DbTransaction transaction, CraftDimensions incoming) => new(
        incoming.Characters.SelectMany(x => MatchingDimension(transaction, CharacterRows, x.Game, x.Identity.Key)).ToArray(),
        incoming.Recipes.SelectMany(x => MatchingDimension(transaction, RecipeRows, x.Game, x.Id)).ToArray(),
        incoming.Professions.SelectMany(x => MatchingDimension(transaction, ProfessionRows, x.Game, x.Id)).ToArray(),
        incoming.Items.SelectMany(x => MatchingDimension(transaction, ItemRows, x.Game, x.Id)).ToArray(),
        incoming.Expansions.SelectMany(x => MatchingDimension(transaction, ExpansionRows, x.Game, x.Key)).ToArray())
    {
        RecipeReagentSlots = incoming.RecipeReagentSlots.SelectMany(x => MatchingDimension(transaction, SlotRows, x.Game,
            x.RecipeId, x.DataSlotType is null ? UnknownDataSlotType : (int)x.DataSlotType.Value + 1, x.DataSlotIndex)).ToArray()
    };
}
