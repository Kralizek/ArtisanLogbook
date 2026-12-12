using System.Data.Common;
using System.Globalization;
using System.Text;

using ArtisanLogbook.History;

using Dapper;

using DuckDB.NET.Data;

namespace ArtisanLogbook.HistoryStore;

public sealed partial class HistoryStore
{
    private const int MaximumStatementParameters = 8192;

    private const string CraftColumns = """
        CraftKey, ContextKey, CharacterKey, RecordedAt, RecipeId, ProfessionId, ProfessionExpansionKey,
        ConcentrationSpent, IngenuityRefund, ConcentrationCurrencyId, HasIngenuityProc, HasResourcefulnessProc,
        MulticraftBonus, InputsComplete, ResourcefulnessComplete, OutputsComplete, ReagentsObserved, OutputsObserved,
        ProvenanceJson, OutputEvidenceJson, ConfigurationEvidenceJson, EvidenceFormatVersion, RecipeSchematicEvidenceJson
        """;

    /// <summary>Observations reconciled and persisted together; bounds memory and statement size.</summary>
    internal int WriteChunkSize { get; init; } = 512;

    // Opaque evidence payloads are unbounded, so a chunk is also flushed once their characters reach this budget.
    private const long WriteChunkPayloadCharacters = 4 * 1024 * 1024;

    /// <summary>Rows known to exist within one write transaction; discarded with it.</summary>
    private sealed class CraftWriteSession
    {
        private readonly Dictionary<GameContext, string> _contextKeys = [];
        public HashSet<string> Contexts { get; } = new(StringComparer.Ordinal);
        public HashSet<DimensionKey> Dimensions { get; } = [];

        public string ContextKeyOf(GameContext game)
        {
            if (!_contextKeys.TryGetValue(game, out string? key))
                _contextKeys.Add(game, key = ContextKey(game));
            return key;
        }
    }

    private readonly record struct DimensionKey(HistoryEntityType Kind, string ContextKey, string Key);

    private sealed class PendingCraft(CraftObservation current, long? craftKey)
    {
        public CraftObservation Current { get; set; } = current;
        public long? CraftKey { get; set; } = craftKey;
        public bool Changed { get; set; }
    }

    /// <summary>
    /// Reconciles observations in order with the outcome of writing each one alone: later occurrences of an
    /// identity see earlier ones. Each chunk is reconciled in memory and then persisted with set-based statements.
    /// Returns false, before persisting the current chunk, once <paramref name="accept"/> rejects a result; the
    /// caller must then roll back.
    /// </summary>
    private bool WriteObservations(IEnumerable<CraftObservation> observations, CraftWriteSession session,
        DbTransaction transaction, bool validate, Func<CraftWriteResult, bool> accept, CancellationToken token)
    {
        List<CraftObservation> chunk = new(WriteChunkSize);
        long payload = 0;
        foreach (CraftObservation observation in observations)
        {
            token.ThrowIfCancellationRequested();
            chunk.Add(observation);
            payload += (observation.ConfigurationEvidence?.Sum(x => (long)x.Payload.Length) ?? 0) +
                (observation.RecipeSchematicEvidence?.Sum(x => (long)x.Payload.Length) ?? 0);
            if (chunk.Count < WriteChunkSize && payload < WriteChunkPayloadCharacters) continue;
            if (!WriteChunk(chunk, session, transaction, validate, accept, token)) return false;
            chunk.Clear();
            payload = 0;
        }
        return chunk.Count == 0 || WriteChunk(chunk, session, transaction, validate, accept, token);
    }

    private bool WriteChunk(List<CraftObservation> chunk, CraftWriteSession session, DbTransaction transaction,
        bool validate, Func<CraftWriteResult, bool> accept, CancellationToken token)
    {
        Dictionary<CraftIdentity, PendingCraft> crafts = ReadExistingCrafts(chunk, transaction, token);
        List<PendingCraft> pending = [];
        List<CraftObservation> changes = [];
        foreach (CraftObservation observation in chunk)
        {
            token.ThrowIfCancellationRequested();
            if (!accept(Reconcile(observation, crafts, pending, changes, validate))) return false;
        }
        Persist(pending, changes, session, transaction, token);
        return true;
    }

    private static CraftWriteResult Reconcile(CraftObservation observation, Dictionary<CraftIdentity, PendingCraft> crafts,
        List<PendingCraft> pending, List<CraftObservation> changes, bool validate)
    {
        if (validate)
        {
            IReadOnlyList<HistoryValidationError> errors = HistoryValidator.Validate([observation]);
            if (errors.Count != 0)
                return new(CraftWriteStatus.Invalid, null, errors, []);
        }

        if (!crafts.TryGetValue(observation.Identity, out PendingCraft? craft))
        {
            craft = new(observation, null) { Changed = true };
            crafts.Add(observation.Identity, craft);
            pending.Add(craft);
            changes.Add(observation);
            return new(CraftWriteStatus.Inserted, observation, [], []);
        }

        CraftObservation existing = craft.Current;
        HistoryMergeResult merge = HistoryReconciler.Merge([existing], [observation]);
        if (!merge.IsSuccessful)
            return new(CraftWriteStatus.Conflict, null, [], merge.Conflicts);

        CraftObservation reconciled = merge.Observations!.Single();
        IReadOnlyList<HistoryValidationError> validation = HistoryValidator.Validate([reconciled]);
        if (validation.Count > 0)
            return new(CraftWriteStatus.Invalid, null, validation, []);
        if (EquivalentIncludingEvidence(existing, reconciled))
            return new(CraftWriteStatus.AlreadyPresent, existing, [], []);

        if (!craft.Changed)
        {
            craft.Changed = true;
            pending.Add(craft);
        }
        craft.Current = reconciled;
        changes.Add(reconciled);
        return new(CraftWriteStatus.Enriched, reconciled, [], []) { PreviousObservation = existing };
    }

    private Dictionary<CraftIdentity, PendingCraft> ReadExistingCrafts(List<CraftObservation> chunk,
        DbTransaction transaction, CancellationToken token)
    {
        CraftIdentity[] identities = chunk.Select(x => x.Identity).Distinct().ToArray();
        DynamicParameters parameters = new();
        StringBuilder values = new();
        for (int i = 0; i < identities.Length; i++)
        {
            values.Append(i == 0 ? "" : ", ").Append(CultureInfo.InvariantCulture, $"($o{i}, $b{i})");
            parameters.Add($"o{i}", identities[i].Origin);
            parameters.Add($"b{i}", identities[i].Observation);
        }

        token.ThrowIfCancellationRequested();
        List<CraftRow> rows = transaction.Connection!.Query<CraftRow>(CraftReadSql + $"""

            JOIN (VALUES {values}) AS Requested(Origin, Observation)
                ON CraftIdentity.IdentityOrigin = Requested.Origin AND CraftIdentity.IdentityObservation = Requested.Observation
            """, parameters, transaction).ToList();
        token.ThrowIfCancellationRequested();

        Dictionary<CraftIdentity, PendingCraft> crafts = new(chunk.Count);
        if (rows.Count == 0) return crafts;
        OnReadCheckpoint("Craft", transaction, token);
        var (reagents, outputs) = ReadCraftChildren(rows.Select(row => row.CraftKey).ToArray(), transaction, token);
        foreach (CraftRow row in rows)
        {
            CraftIdentity identity = new(row.IdentityOrigin, row.IdentityObservation);
            crafts.Add(identity, new(MaterializeObservation(row, identity,
                reagents.GetValueOrDefault(row.CraftKey) ?? [], outputs.GetValueOrDefault(row.CraftKey) ?? []), row.CraftKey));
        }
        return crafts;
    }

    private static void Persist(List<PendingCraft> pending, List<CraftObservation> changes, CraftWriteSession session,
        DbTransaction transaction, CancellationToken token)
    {
        if (changes.Count == 0) return;
        token.ThrowIfCancellationRequested();

        InsertRows(transaction, "INSERT INTO GameContext (ContextKey, ProjectId, ProgressionTrack) VALUES ", 3,
            changes.Select(x => x.Game).Distinct().Where(game => session.Contexts.Add(session.ContextKeyOf(game)))
                .Select(game => new object?[] { session.ContextKeyOf(game), (int)game.Project, game.ProgressionTrack }).ToList(),
            " ON CONFLICT DO NOTHING");
        HashSet<DimensionKey> inserted = EnsurePlaceholders(changes, session, transaction, token);
        AppendJournal(changes, inserted, session, transaction);
        token.ThrowIfCancellationRequested();

        List<PendingCraft> updates = pending.Where(x => x.CraftKey is not null).ToList();
        List<PendingCraft> inserts = pending.Where(x => x.CraftKey is null).ToList();
        if (inserts.Count > 0)
        {
            long[] keys = transaction.Connection!.Query<long>("SELECT nextval('CraftKeySequence') FROM range($count)",
                new { count = (long)inserts.Count }, transaction).Order().ToArray();
            for (int i = 0; i < inserts.Count; i++)
                inserts[i].CraftKey = keys[i];
            InsertRows(transaction, "INSERT INTO CraftIdentity (IdentityOrigin, IdentityObservation, CraftKey) VALUES ", 3,
                inserts.Select(x => new object?[] { x.Current.Identity.Origin, x.Current.Identity.Observation, x.CraftKey }).ToList());
            InsertRows(transaction, "INSERT INTO CraftShortId (ShortId, CraftKey) VALUES ", 2,
                inserts.Select(x => new object?[] { x.Current.Identity.ShortId, x.CraftKey }).ToList());
            InsertRows(transaction, $"INSERT INTO Craft ({CraftColumns}) VALUES ", 23,
                inserts.Select(x => CraftRowValues(x.Current, x.CraftKey!.Value, session)).ToList());
        }

        if (updates.Count > 0)
        {
            long[] updated = updates.Select(x => x.CraftKey!.Value).ToArray();
            transaction.Connection!.Execute("DELETE FROM CraftReagent WHERE CraftKey IN $updated", new { updated }, transaction);
            transaction.Connection!.Execute("DELETE FROM CraftOutput WHERE CraftKey IN $updated", new { updated }, transaction);
            transaction.Connection!.Execute("""
                UPDATE Craft SET
                    ContextKey = $ContextKey, CharacterKey = $CharacterKey, RecordedAt = $RecordedAt,
                    RecipeId = $RecipeId, ProfessionId = $ProfessionId, ProfessionExpansionKey = $ProfessionExpansionKey,
                    ConcentrationSpent = $ConcentrationSpent, IngenuityRefund = $IngenuityRefund,
                    ConcentrationCurrencyId = $ConcentrationCurrencyId, HasIngenuityProc = $HasIngenuityProc,
                    HasResourcefulnessProc = $HasResourcefulnessProc, MulticraftBonus = $MulticraftBonus,
                    InputsComplete = $InputsComplete, ResourcefulnessComplete = $ResourcefulnessComplete,
                    OutputsComplete = $OutputsComplete, ReagentsObserved = $ReagentsObserved,
                    OutputsObserved = $OutputsObserved, ProvenanceJson = $ProvenanceJson,
                    OutputEvidenceJson = $OutputEvidenceJson, ConfigurationEvidenceJson = $ConfigurationEvidenceJson,
                    EvidenceFormatVersion = $EvidenceFormatVersion, RecipeSchematicEvidenceJson = $RecipeSchematicEvidenceJson
                WHERE CraftKey = $CraftKey
                """, updates.Select(x => CraftValues(x.Current, x.CraftKey!.Value)), transaction);
        }

        token.ThrowIfCancellationRequested();
        InsertRows(transaction, "INSERT INTO CraftReagent (CraftKey, ItemId, AllocatedQuantity, ReturnedQuantity, Role) VALUES ", 5,
            pending.SelectMany(x => (x.Current.Reagents ?? []).Select(reagent => new object?[]
            {
                x.CraftKey, reagent.ItemId, reagent.AllocatedQuantity,
                reagent.ReturnedQuantity?.ToString(CultureInfo.InvariantCulture),
                reagent.Role is null ? null : (short)reagent.Role.Value
            })).ToList());
        InsertRows(transaction, "INSERT INTO CraftOutput (CraftKey, ItemId, QualityKey, Quality, Quantity) VALUES ", 5,
            pending.SelectMany(x => (x.Current.Outputs ?? []).Select(output => new object?[]
            {
                x.CraftKey, output.ItemId, output.Quality ?? -1, output.Quality, output.Quantity
            })).ToList());
    }

    /// <summary>Inserts missing placeholder dimensions referenced by stored observations; returns those inserted.</summary>
    private static HashSet<DimensionKey> EnsurePlaceholders(List<CraftObservation> changes, CraftWriteSession session,
        DbTransaction transaction, CancellationToken token)
    {
        HashSet<DimensionKey> inserted = [];
        foreach (IGrouping<HistoryEntityType, DimensionKey> kind in changes
            .SelectMany(x => ReferencedDimensions(x, session)).Where(session.Dimensions.Add).GroupBy(x => x.Kind))
        {
            token.ThrowIfCancellationRequested();
            (string table, string column, bool numeric) = kind.Key switch
            {
                HistoryEntityType.Character => ("Character", "IdentityKey", false),
                HistoryEntityType.Recipe => ("Recipe", "RecipeId", true),
                HistoryEntityType.Profession => ("Profession", "ProfessionId", true),
                HistoryEntityType.Item => ("Item", "ItemId", true),
                HistoryEntityType.Expansion => ("Expansion", "ExpansionKey", false),
                _ => throw new InvalidOperationException($"Unexpected placeholder kind: {kind.Key}.")
            };
            InsertRows(transaction, $"INSERT INTO {table} (ContextKey, {column}) VALUES ", 2,
                kind.Select(x => new object?[]
                {
                    x.ContextKey, numeric ? int.Parse(x.Key, NumberStyles.Integer, CultureInfo.InvariantCulture) : x.Key
                }).ToList(),
                $" ON CONFLICT DO NOTHING RETURNING ContextKey, CAST({column} AS VARCHAR)",
                reader => inserted.Add(new(kind.Key, reader.GetString(0), reader.GetString(1))));
        }
        return inserted;
    }

    // The placeholders StoreObservation ensured for one observation, in the order their changes were journaled.
    private static IEnumerable<DimensionKey> ReferencedDimensions(CraftObservation observation, CraftWriteSession session)
    {
        string context = session.ContextKeyOf(observation.Game);
        yield return new(HistoryEntityType.Character, context, observation.Character.Key);
        if (observation.RecipeId is int recipeId)
            yield return new(HistoryEntityType.Recipe, context, recipeId.ToString(CultureInfo.InvariantCulture));
        if (observation.ProfessionId is int professionId)
            yield return new(HistoryEntityType.Profession, context, professionId.ToString(CultureInfo.InvariantCulture));
        if (observation.ProfessionExpansionKey is string expansionKey)
            yield return new(HistoryEntityType.Expansion, context, expansionKey);
        IEnumerable<int> items = (observation.Reagents ?? []).Select(x => x.ItemId)
            .Concat((observation.Outputs ?? []).Select(x => x.ItemId))
            .Concat((observation.OutputEvidence ?? []).SelectMany(evidence => evidence.Callbacks)
                .SelectMany(callback => callback.Returns.Select(x => x.ItemId).Prepend(callback.Output.ItemId)));
        foreach (int itemId in items)
            yield return new(HistoryEntityType.Item, context, itemId.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Journals each stored observation after the placeholders it introduced, as sequential writes would, with one
    /// contiguous block of revisions allocated on the transactional revision row.
    /// </summary>
    private static void AppendJournal(List<CraftObservation> changes, HashSet<DimensionKey> inserted,
        CraftWriteSession session, DbTransaction transaction)
    {
        List<object?[]> journal = [];
        HashSet<DimensionKey> recorded = [];
        foreach (CraftObservation change in changes)
        {
            foreach (DimensionKey dimension in ReferencedDimensions(change, session))
                if (inserted.Contains(dimension) && recorded.Add(dimension))
                    journal.Add([null, (int)dimension.Kind, dimension.ContextKey, dimension.Key, null, null, null]);
            journal.Add([null, (int)HistoryEntityType.Craft, session.ContextKeyOf(change.Game),
                change.Identity.Origin, change.Identity.Observation, null, null]);
        }

        // Rollback restores this row, so a rejected batch leaves no gap in revisions.
        long last = transaction.Connection!.QuerySingle<long>("""
            UPDATE HistoryRevision SET CurrentRevision = CurrentRevision + $count WHERE Id = 1
            RETURNING CurrentRevision
            """, new { count = (long)journal.Count }, transaction);
        long revision = last - journal.Count;
        foreach (object?[] row in journal)
            row[0] = ++revision;
        InsertRows(transaction, """
            INSERT INTO HistoryChange (Revision, EntityType, ContextKey, IdentityKey, Observation, DataSlotTypeKey, DataSlotIndex)
            VALUES
            """, 7, journal);
    }

    private static object?[] CraftRowValues(CraftObservation observation, long craftKey, CraftWriteSession session) =>
    [
        craftKey, session.ContextKeyOf(observation.Game), observation.Character.Key,
        observation.RecordedAt.ToString("O", CultureInfo.InvariantCulture), observation.RecipeId, observation.ProfessionId,
        observation.ProfessionExpansionKey, observation.ConcentrationSpent, observation.IngenuityRefund,
        observation.ConcentrationCurrencyId, observation.HasIngenuityProc, observation.HasResourcefulnessProc,
        observation.MulticraftBonus, observation.InputsComplete, observation.ResourcefulnessComplete,
        observation.OutputsComplete, observation.Reagents is not null, observation.Outputs is not null,
        Serialize(observation.Provenance), Serialize(observation.OutputEvidence), Serialize(observation.ConfigurationEvidence),
        EvidenceFormatVersion, Serialize(observation.RecipeSchematicEvidence)
    ];

    /// <summary>Executes a multi-row VALUES statement per bounded group of rows, with positional parameters.</summary>
    private static void InsertRows(DbTransaction transaction, string insert, int columns, IReadOnlyList<object?[]> rows,
        string suffix = "", Action<DbDataReader>? read = null)
    {
        int perStatement = Math.Max(1, MaximumStatementParameters / columns);
        string row = "(" + string.Join(", ", Enumerable.Repeat("?", columns)) + ")";
        for (int start = 0; start < rows.Count; start += perStatement)
        {
            int count = Math.Min(perStatement, rows.Count - start);
            using DuckDBCommand command = CreateCommand(
                insert + string.Join(", ", Enumerable.Repeat(row, count)) + suffix, transaction);
            for (int i = start; i < start + count; i++)
                AddParameters(command, rows[i]);
            if (read is null)
            {
                command.ExecuteNonQuery();
                continue;
            }
            using DbDataReader reader = command.ExecuteReader();
            while (reader.Read())
                read(reader);
        }
    }
}
