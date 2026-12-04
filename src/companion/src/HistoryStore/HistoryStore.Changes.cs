using System.Data.Common;
using System.Globalization;

using ArtisanLogbook.History;

using Dapper;

namespace ArtisanLogbook.HistoryStore;

public enum HistoryEntityType
{
    Craft = 0,
    Character = 1,
    Recipe = 2,
    Profession = 3,
    Item = 4,
    Expansion = 5,
    RecipeReagentSlot = 6
}

/// <summary>Portable identity. DimensionKey is an invariant ID, character key or expansion key.
/// Recipe slots additionally retain their nullable data-slot type and required data-slot index.</summary>
public sealed record HistoryChange(
    long Revision, HistoryEntityType EntityType, GameContext Game,
    CraftIdentity? CraftIdentity, string? DimensionKey,
    RecipeReagentDataSlotType? DataSlotType, int? DataSlotIndex);

/// <summary>Changes and their current canonical contents from one snapshot, not historical row versions.</summary>
public sealed record HistoryChangePage(
    IReadOnlyList<HistoryChange> Changes, long NextRevision, long UpperRevision,
    bool HasMore, CraftHistory History);

/// <summary>
/// A random token recorded against a revision of one database file. A file contains the mark only if it descends
/// from the file state in which the mark was recorded, and therefore holds the same revisions through it.
/// </summary>
public sealed record HistoryRevisionMark(long Revision, Guid Token);

public sealed partial class HistoryStore
{
    public const int MaximumChangePageSize = 500;

    private const string RevisionTableSql = """
        CREATE TABLE HistoryRevision (
            Id INTEGER PRIMARY KEY CHECK (Id = 1),
            CurrentRevision BIGINT NOT NULL CHECK (CurrentRevision >= 0)
        )
        """;

    private const string ChangeTableSql = """
        CREATE TABLE HistoryChange (
            Revision BIGINT PRIMARY KEY,
            EntityType INTEGER NOT NULL,
            ContextKey VARCHAR NOT NULL,
            IdentityKey VARCHAR NOT NULL,
            Observation VARCHAR,
            DataSlotTypeKey INTEGER,
            DataSlotIndex INTEGER
        )
        """;

    public long GetCurrentRevision(CancellationToken cancellationToken = default) =>
        ReadSnapshot((transaction, token) => ReadRevision(transaction, token), cancellationToken);

    /// <summary>
    /// Returns the stable identifier of this database incarnation. Revisions are only ordered within one database ID.
    /// </summary>
    public Guid GetDatabaseId(CancellationToken cancellationToken = default) =>
        ReadSnapshot((transaction, token) =>
        {
            token.ThrowIfCancellationRequested();
            bool present = transaction.Connection!.ExecuteScalar<long>("""
                SELECT COUNT(*) FROM information_schema.tables
                WHERE table_schema = 'main' AND table_name = 'HistoryDatabase'
                """, transaction: transaction) > 0;
            string? id = present
                ? transaction.Connection!.ExecuteScalar<string?>(
                    "SELECT DatabaseId FROM HistoryDatabase WHERE Id = 1", transaction: transaction)
                : null;
            if (id is null || !Guid.TryParseExact(id, "D", out Guid databaseId))
                throw new InvalidOperationException(
                    "The history database has no identity yet. Open it with a writable HistoryStore to assign one.");
            return databaseId;
        }, cancellationToken);

    /// <summary>
    /// Returns a mark of the current revision, recording a new random one unless that revision is already marked.
    /// Unlike revision numbers or journal contents, a mark cannot be reproduced by a restored or rolled-back copy
    /// of this database that later reaches the same revision again.
    /// </summary>
    public HistoryRevisionMark MarkCurrentRevision(CancellationToken cancellationToken = default)
    {
        using Operation operation = AdmitOperation(cancellationToken);
        CancellationToken token = operation.Token;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            ThrowIfReadOnly();
            using DbTransaction transaction = _writerConnection.BeginTransaction();
            long revision = ReadRevision(transaction, token);
            string? existing = _writerConnection.ExecuteScalar<string?>(
                "SELECT Token FROM HistoryRevisionMark WHERE Revision = $revision", new { revision }, transaction);
            Guid mark;
            if (existing is null)
            {
                mark = Guid.NewGuid();
                _writerConnection.Execute("INSERT INTO HistoryRevisionMark (Revision, Token) VALUES ($revision, $token)",
                    new { revision, token = mark.ToString("D") }, transaction);
            }
            else if (!Guid.TryParseExact(existing, "D", out mark))
                throw new InvalidDataException("A stored history revision mark is malformed; preserve the database for recovery.");
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return new(revision, mark);
        }
    }

    /// <summary>Returns whether this database still contains the given mark, and so every revision through it.</summary>
    public bool ContainsRevisionMark(HistoryRevisionMark mark, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mark);
        return ReadSnapshot((transaction, token) =>
        {
            if (mark.Revision > ReadRevision(transaction, token))
                return false;
            bool present = transaction.Connection!.ExecuteScalar<long>("""
                SELECT COUNT(*) FROM information_schema.tables
                WHERE table_schema = 'main' AND table_name = 'HistoryRevisionMark'
                """, transaction: transaction) > 0;
            return present && transaction.Connection!.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM HistoryRevisionMark WHERE Revision = $revision AND Token = $token",
                new { revision = mark.Revision, token = mark.Token.ToString("D") }, transaction) > 0;
        }, cancellationToken);
    }

    private static long ReadRevision(DbTransaction transaction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ReadStoredSchemaVersion(transaction, token) != CurrentSchemaVersion)
            throw new InvalidOperationException("Change tracking requires schema v3. Open this database with a writable HistoryStore to migrate it.");
        return transaction.Connection!.QuerySingle<long>(
            "SELECT CurrentRevision FROM HistoryRevision WHERE Id = 1", transaction: transaction);
    }

    private static void RecordCraftChange(CraftObservation craft, DbTransaction transaction) =>
        RecordChange(HistoryEntityType.Craft, craft.Game, craft.Identity.Origin, craft.Identity.Observation,
            null, null, transaction);

    private static void RecordChange(HistoryEntityType kind, GameContext game, string key, string? observation,
        int? slotType, int? slotIndex, DbTransaction transaction)
    {
        // All canonical writers contend on this transactional row. Unlike nextval(), rollback
        // restores it and an overlapping stale writer cannot commit a lower revision later.
        long revision = transaction.Connection!.QuerySingle<long>("""
            UPDATE HistoryRevision SET CurrentRevision = CurrentRevision + 1 WHERE Id = 1
            RETURNING CurrentRevision
            """, transaction: transaction);
        transaction.Connection!.Execute("""
            INSERT INTO HistoryChange VALUES ($revision, $kind, $context, $key, $observation, $slotType, $slotIndex)
            """, new { revision, kind = (int)kind, context = ContextKey(game), key, observation, slotType, slotIndex }, transaction);
    }

    private static void ValidateChangeSchema(DbConnection connection)
    {
        foreach (var (table, required) in new (string, string[])[]
        {
            ("HistoryRevision", ["Id", "CurrentRevision"]),
            ("HistoryChange", ["Revision", "EntityType", "ContextKey", "IdentityKey", "Observation", "DataSlotTypeKey", "DataSlotIndex"])
        })
        {
            HashSet<string> columns = connection.Query<string>("""
                SELECT column_name FROM information_schema.columns WHERE table_schema = 'main' AND table_name = $table
                """, new { table }).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!required.All(columns.Contains))
                throw new InvalidOperationException("The history change journal schema is incomplete; preserve the database for recovery.");
        }
        if (connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM HistoryRevision WHERE Id = 1 AND CurrentRevision >= 0") != 1)
            throw new InvalidOperationException("The history revision allocator is missing; preserve the database for recovery.");
    }

    private void MigrateChangeJournal()
    {
        using DbTransaction transaction = _writerConnection.BeginTransaction();
        _writerConnection.Execute(RevisionTableSql, transaction: transaction);
        _writerConnection.Execute(ChangeTableSql, transaction: transaction);
        _writerConnection.Execute($"""
            INSERT INTO HistoryChange
            SELECT row_number() OVER (ORDER BY EntityType, ContextKey, IdentityKey, Observation, DataSlotTypeKey, DataSlotIndex),
                EntityType, ContextKey, IdentityKey, Observation, DataSlotTypeKey, DataSlotIndex
            FROM (
                SELECT {(int)HistoryEntityType.Craft} AS EntityType, c.ContextKey, i.IdentityOrigin AS IdentityKey,
                    i.IdentityObservation AS Observation, NULL::INTEGER AS DataSlotTypeKey, NULL::INTEGER AS DataSlotIndex
                FROM Craft c JOIN CraftIdentity i USING (CraftKey)
                UNION ALL SELECT {(int)HistoryEntityType.Character}, ContextKey, IdentityKey, NULL, NULL, NULL FROM Character
                UNION ALL SELECT {(int)HistoryEntityType.Recipe}, ContextKey, CAST(RecipeId AS VARCHAR), NULL, NULL, NULL FROM Recipe
                UNION ALL SELECT {(int)HistoryEntityType.Profession}, ContextKey, CAST(ProfessionId AS VARCHAR), NULL, NULL, NULL FROM Profession
                UNION ALL SELECT {(int)HistoryEntityType.Item}, ContextKey, CAST(ItemId AS VARCHAR), NULL, NULL, NULL FROM Item
                UNION ALL SELECT {(int)HistoryEntityType.Expansion}, ContextKey, ExpansionKey, NULL, NULL, NULL FROM Expansion
                UNION ALL SELECT {(int)HistoryEntityType.RecipeReagentSlot}, ContextKey, CAST(RecipeId AS VARCHAR), NULL,
                    DataSlotTypeKey, DataSlotIndex FROM RecipeReagent
            ) baseline
            """, transaction: transaction);
        _writerConnection.Execute("""
            INSERT INTO HistoryRevision SELECT 1, COALESCE(MAX(Revision), 0) FROM HistoryChange;
            UPDATE __HistoryStoreMigration SET Version = 3, AppliedAt = $now WHERE Version = 2
            """, new { now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) }, transaction);
        transaction.Commit();
    }

    /// <summary>
    /// Returns at most maxChanges journal records with afterRevision &lt; revision &lt;= upperRevision.
    /// Omit throughRevision to capture the current committed upper boundary; reuse UpperRevision
    /// on subsequent pages of that scan. Contents are current at this page's snapshot.
    /// </summary>
    public HistoryChangePage ReadChangesSince(long afterRevision, int maxChanges = 100,
        CancellationToken cancellationToken = default, long? throughRevision = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterRevision);
        if (maxChanges is < 1 or > MaximumChangePageSize)
            throw new ArgumentOutOfRangeException(nameof(maxChanges));
        if (throughRevision < afterRevision)
            throw new ArgumentOutOfRangeException(nameof(throughRevision));
        return ReadSnapshot((transaction, token) =>
        {
            long current = ReadRevision(transaction, token);
            long upper = throughRevision ?? current;
            if (afterRevision > current || upper > current)
                throw new ArgumentOutOfRangeException(nameof(afterRevision), "The cursor exceeds this database's committed revision.");
            List<ChangeRow> rows = transaction.Connection!.Query<ChangeRow>("""
                SELECT h.*, g.ProjectId, g.ProgressionTrack FROM HistoryChange h
                JOIN GameContext g USING (ContextKey)
                WHERE Revision > $afterRevision AND Revision <= $upper
                ORDER BY Revision LIMIT $limit
                """, new { afterRevision, upper, limit = maxChanges + 1 }, transaction).ToList();
            bool more = rows.Count > maxChanges;
            if (more) rows.RemoveAt(maxChanges);
            OnReadCheckpoint("HistoryChanges", transaction, token);
            HistoryChange[] changes = rows.Select(row => new HistoryChange(row.Revision,
                (HistoryEntityType)row.EntityType, new((GameProject)row.ProjectId, row.ProgressionTrack),
                row.EntityType == (int)HistoryEntityType.Craft ? new(row.IdentityKey, row.Observation!) : null,
                row.EntityType == (int)HistoryEntityType.Craft ? null : row.IdentityKey,
                row.DataSlotTypeKey is null or UnknownDataSlotType ? null :
                    EnumValue<RecipeReagentDataSlotType>(row.DataSlotTypeKey.Value - 1, "data-slot type"),
                row.DataSlotIndex)).ToArray();
            CraftHistory history = ReadChangedHistory(rows, transaction, token);
            return new HistoryChangePage(changes, more ? rows[^1].Revision : upper, upper, more, history);
        }, cancellationToken);
    }

    private sealed class ChangeRow
    {
        public long Revision { get; set; }
        public int EntityType { get; set; }
        public string ContextKey { get; set; } = null!;
        public string IdentityKey { get; set; } = null!;
        public string? Observation { get; set; }
        public int? DataSlotTypeKey { get; set; }
        public int? DataSlotIndex { get; set; }
        public int ProjectId { get; set; }
        public string? ProgressionTrack { get; set; }
    }

    private CraftHistory ReadChangedHistory(List<ChangeRow> changes, DbTransaction transaction, CancellationToken token)
    {
        var identities = changes.Where(x => x.EntityType == (int)HistoryEntityType.Craft)
            .Select(x => new CraftIdentity(x.IdentityKey, x.Observation!)).Distinct().ToArray();
        List<CraftObservation> crafts = [];
        if (identities.Length > 0)
        {
            long[] keys = transaction.Connection!.Query<long>("""
                SELECT CraftKey FROM CraftShortId WHERE ShortId IN $shortIds
                """, new { shortIds = identities.Select(x => x.ShortId).ToArray() }, transaction).ToArray();
            CraftRow[] rows = transaction.Connection!.Query<CraftRow>(CraftReadSql + """

                WHERE Craft.CraftKey IN $keys
                ORDER BY IdentityOrigin, IdentityObservation
                """, new { keys }, transaction).ToArray();
            if (!rows.Select(x => new CraftIdentity(x.IdentityOrigin, x.IdentityObservation)).ToHashSet().SetEquals(identities))
                throw new InvalidDataException("A journaled craft's canonical identity or local lookup is missing.");
            var (reagents, outputs) = ReadCraftChildren(keys, transaction, token);
            foreach (CraftRow row in rows)
            {
                token.ThrowIfCancellationRequested();
                crafts.Add(MaterializeObservation(row, new(row.IdentityOrigin, row.IdentityObservation),
                    reagents.GetValueOrDefault(row.CraftKey) ?? [], outputs.GetValueOrDefault(row.CraftKey) ?? []));
            }
        }

        Dictionary<HistoryEntityType, HashSet<(string Context, string Key)>> selected = [];
        void Select(HistoryEntityType kind, GameContext game, string key) =>
            SelectKey(kind, ContextKey(game), key);
        void SelectKey(HistoryEntityType kind, string context, string key)
        {
            if (!selected.TryGetValue(kind, out var keys)) selected.Add(kind, keys = []);
            keys.Add((context, key));
        }
        string Number(int number) => number.ToString(CultureInfo.InvariantCulture);
        foreach (ChangeRow change in changes.Where(x => x.EntityType != (int)HistoryEntityType.Craft))
            SelectKey((HistoryEntityType)change.EntityType, change.ContextKey, change.IdentityKey);
        foreach (CraftObservation craft in crafts)
        {
            Select(HistoryEntityType.Character, craft.Game, craft.Character.Key);
            if (craft.RecipeId is int recipe) Select(HistoryEntityType.Recipe, craft.Game, Number(recipe));
            if (craft.ProfessionId is int profession) Select(HistoryEntityType.Profession, craft.Game, Number(profession));
            if (craft.ProfessionExpansionKey is string expansion) Select(HistoryEntityType.Expansion, craft.Game, expansion);
            foreach (int item in (craft.Reagents ?? []).Select(x => x.ItemId)
                .Concat((craft.Outputs ?? []).Select(x => x.ItemId))
                .Concat((craft.OutputEvidence ?? []).SelectMany(x => x.Callbacks)
                    .SelectMany(x => x.Returns.Select(r => r.ItemId).Append(x.Output.ItemId))))
                Select(HistoryEntityType.Item, craft.Game, Number(item));
        }
        foreach (var key in selected.GetValueOrDefault(HistoryEntityType.RecipeReagentSlot) ?? [])
            SelectKey(HistoryEntityType.Recipe, key.Context, key.Key);
        CharacterDimension[] characters = ReadSelected(CharacterRows, HistoryEntityType.Character);
        RecipeDimension[] recipes = ReadSelected(RecipeRows, HistoryEntityType.Recipe);
        foreach (RecipeDimension recipe in recipes)
        {
            if (recipe.ProfessionId is int profession) Select(HistoryEntityType.Profession, recipe.Game, Number(profession));
            if (recipe.ProfessionExpansionKey is string expansion) Select(HistoryEntityType.Expansion, recipe.Game, expansion);
        }
        RecipeReagentSlot[] slots = ReadSelected(SlotRows, HistoryEntityType.Recipe);
        foreach (RecipeReagentSlot slot in slots)
            foreach (int item in slot.CandidateItemIds ?? [])
                Select(HistoryEntityType.Item, slot.Game, Number(item));
        List<ProfessionDimension> professions = [];
        HashSet<(GameContext, int)> visited = [];
        while (true)
        {
            ProfessionDimension[] batch = ReadSelected(ProfessionRows, HistoryEntityType.Profession)
                .Where(x => visited.Add((x.Game, x.Id))).ToArray();
            if (batch.Length == 0) break;
            selected[HistoryEntityType.Profession].Clear();
            professions.AddRange(batch);
            foreach (ProfessionDimension profession in batch)
                if (profession.ParentId is int parent && !visited.Contains((profession.Game, parent)))
                    Select(HistoryEntityType.Profession, profession.Game, Number(parent));
        }
        return new(crafts, new(characters, recipes, professions, ReadSelected(ItemRows, HistoryEntityType.Item),
            ReadSelected(ExpansionRows, HistoryEntityType.Expansion))
        { RecipeReagentSlots = slots });

        T[] ReadSelected<T>(DimensionRows<T> mapping, HistoryEntityType kind)
        {
            token.ThrowIfCancellationRequested();
            if (!selected.TryGetValue(kind, out var keys) || keys.Count == 0) return [];
            DynamicParameters parameters = new();
            string values = string.Join(", ", keys.Select((key, index) =>
            {
                parameters.Add($"context{index}", key.Context);
                parameters.Add($"key{index}", mapping.Key is "IdentityKey" or "ExpansionKey"
                    ? (object)key.Key : int.Parse(key.Key, CultureInfo.InvariantCulture));
                return $"($context{index}, $key{index})";
            }));
            return transaction.Connection!.Query<ExchangeDimensionRow>(DimensionSelect(mapping) + $"""
                 WHERE (d.ContextKey, d.{mapping.Key}) IN (VALUES {values})
                 ORDER BY g.ProjectId, g.ProgressionTrack NULLS FIRST, d.{mapping.Key}{mapping.AdditionalKeys}
                """, parameters, transaction, buffered: false).Select(row =>
                {
                    token.ThrowIfCancellationRequested();
                    return mapping.Map(row, new((GameProject)row.ProjectId, row.ProgressionTrack));
                }).ToArray();
        }
    }
}
