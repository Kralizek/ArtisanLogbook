# Durable local history changes

C03 records canonical mutations for future C08 incremental synchronization.
It does not own device IDs, remote storage, publication checkpoints, transport,
retry scheduling or conflict reporting. Revisions belong to one local database:
they are not timestamps, remote identities or comparable between devices.
Replacing or erasing a database requires a new synchronization baseline.

## Schema and bootstrap

Schema v3 adds:

- `HistoryRevision`: one constrained singleton row with `CurrentRevision`.
- `HistoryChange`: an append-only journal, keyed by `Revision`, containing the
  entity kind and its complete canonical identity, not copies of entity data.

Craft entries retain both identity origin and observation. Dimension entries
retain their kind, structured game context (via the existing context table),
and stable key. Recipe reagent slots retain recipe ID, nullable data-slot type
and data-slot index independently. Character and expansion keys stay strings;
numeric keys use invariant decimal strings in the public API. No DuckDB
surrogate key is a portable identity.

A writer opening an intact schema-v2 database transactionally creates the two
tables, backfills **every existing craft and dimension**, initializes the
revision counter, and advances the schema marker. The backfill includes
unreferenced metadata, recipe slots, and reference-only dimensions. Reagents,
outputs, provenance, all evidence variants and identities remain in place.
New databases start at revision zero. An upgraded database starts with a
nonzero baseline when it has existing canonical entities.

Begin a first publication at revision zero; pre-migration history participates
in the same paginated scan as new history. No erase/reimport or special C08
snapshot-required flag is necessary. A large migration makes one sequential
baseline pass, not one full-history pass per later incremental read.

Journal creation/backfill/version advancement either all commit or all roll
back. A failed migration leaves v2 canonical history available for recovery and
retry. Existing additive nullable-column and derived short-ID maintenance is
unchanged. Back up important history before upgrading; do not repair a damaged
schema by dropping canonical tables. Unsupported earlier development schemas
remain unsupported and are never overwritten.

Read-only opens never migrate. The change APIs explicitly reject v2 and direct
the caller to open it once with a writer; existing older-schema diagnostic
behavior is retained. After migration, read-only change reads and analytics
need no writer and do not advance the journal.

## Mutation and commit ordering

`Write`, `WriteBatch`, `WriteDimensions` and `WriteStagedHistory` use shared
observation/dimension persistence and the existing C01/C02 reconciler.
New crafts, compatible fact enrichment and newly attached evidence are
journaled. Dimension comparison uses the same canonical serialized values as
the existing change counts. Inserted reference-only rows are journaled too,
but referencing an existing row is not a change. Later metadata enrichment
of a placeholder is a separate change. Game context has no mutable metadata
apart from its own identity and travels with each entity.

Each actual entity mutation transactionally updates the singleton revision row
with `UPDATE ... RETURNING`, then inserts its journal identity in the **same
transaction** as the canonical write. Each journal record has a distinct
revision. Several genuine enrichments of the same entity, even within a staged
transaction, may have separate records. A multi-entity commit publishes its
entire contiguous revision range atomically. No-ops, rejected writes,
cancellation and rollback consume no revisions. Reopening retains committed
revisions. Database exceptions propagate; partial changes are not published.

The existing per-store writer lock serializes complete writer transactions.
Continue to use **one HistoryStore writer per database**, including migration.
Complete writable schema initialization before admitting application readers;
close external connections during an upgrade rather than racing schema changes.
Independent reader connections use explicit DuckDB MVCC transactions and
never require the writer lock. Native database file locking still governs
other processes; no multi-process writer service is introduced.

The allocator row is also a database-level ordering barrier: overlapping
connections attempting to update it conflict, including a stale snapshot that
tries to update after another writer commits. Such a transaction fails and must
be rolled back, not assigned a speculative revision or silently retried by C03.
A transaction therefore cannot commit a lower allocated revision after a
higher one has become visible to a reader. Uncommitted allocations remain
invisible, and rollback restores the counter.

`nextval()` is deliberately not used for revisions. DuckDB's
[sequence implementation](https://github.com/duckdb/duckdb/blob/v1.5.0/src/catalog/catalog_entry/sequence_catalog_entry.cpp)
increments a shared counter under a mutex, outside transactional row-version
allocation; allocation order is not commit order and rollback is not an
allocator rollback. The existing craft surrogate sequence is unaffected:
gaps there are harmless. DuckDB documents its
[optimistic row-update conflicts](https://duckdb.org/docs/1.5/connect/concurrency.html).
The journal tests exercise both overlapping and stale-snapshot allocator
updates using the actual shipped DuckDB provider, as well as readers during
uncommitted imports. Arbitrary external SQL changes to canonical tables bypass
C03 and are unsupported.

## Incremental API

```csharp
long latest = store.GetCurrentRevision(cancellationToken);
HistoryChangePage page = store.ReadChangesSince(
    afterRevision: checkpoint,
    maxChanges: 100,
    cancellationToken: cancellationToken);

while (true)
{
    // Consume this page, including the final page, before advancing its checkpoint.
    if (!page.HasMore) break;
    page = store.ReadChangesSince(page.NextRevision, 100,
        cancellationToken, throughRevision: page.UpperRevision);
}
```

`GetCurrentRevision` reads the last committed local high-water mark, not a
reservation. `ReadChangesSince` has these contracts:

- `afterRevision` is exclusive, nonnegative, and cannot exceed the database's
  current revision. Page sizes are 1-500 journal records, not entity count or
  byte count.
- Omitted `throughRevision` captures the current committed revision as
  `UpperRevision`. Reuse that boundary to finish a finite scan while new writes
  continue. An explicit boundary must be between the cursor and the current
  revision.
- `Changes` is ordered by revision, with no gaps caused by pagination.
  `NextRevision` is the last returned revision while `HasMore` is true; on
  completion it is `UpperRevision`. An empty page has `HasMore == false` and
  completes that window. Never checkpoint an upper boundary before consuming
  all pages through it.
- The same entity can appear repeatedly across pages or revision windows.
  Every journal record is returned once within a cursor scan; `History`
  deduplicates selected entities to their **current canonical state**, not an
  earlier historical version.
- `History` includes selected crafts, all their children/evidence, changed
  dimensions (including those without crafts), and relevant dimension
  dependencies. Recipe selections include their catalog reagent slots and
  candidate items; profession ancestors are included. Related unchanged
  metadata is allowed in a page without manufacturing journal records.
- Identity selection, revision boundaries, canonical facts, child rows,
  evidence and dimensions all use **one page snapshot**. A concurrent commit
  cannot change contents halfway through a page. Separate pages are separate
  snapshots: their current contents may include an enrichment newer than the
  fixed journal upper boundary. Its later journal entry is still returned in
  the next window; publishing that state twice is safe under reconciliation.
- Selection is by journal revision and canonical keys, not `ReadHistory` or a
  full snapshot export on each call. Craft headers and their children are
  fetched in groups, resolving local keys through the existing indexed
  short-ID table and verifying the complete canonical identities.
  Short IDs and surrogate keys never replace the journal's portable identity.
  Dimension kinds and profession ancestor levels are
  fetched in groups using the PR #99 canonical dimension mappings. The bounded
  page materializes its selected `CraftHistory` using the same evidence-aware
  materializer as snapshot export. It does not retain the complete database.

The page's existing canonical `CraftHistory` is suitable input to C15 without
inventing a second model or coupling C03 to archive serialization. Full exports
continue to use `ReadHistorySnapshot` and its ordered streaming datasets.
Per-entity evidence, recipe slot catalogs and candidate collections can
themselves be large: the incremental page bounds journal records, not bytes.
Consumers should choose smaller pages for large evidence payloads.

## Database identity

Every database also has a random, stable **database ID** in the singleton
`HistoryDatabase` table, exposed by `GetDatabaseId()`. A writer creates it for
new databases and adds it in place, as a separate additive step, to existing
v2 or v3 databases without changing the schema version. A copied or restored
file keeps its ID; a new or erased database gets a new one. Revisions are
comparable only within one database ID. A read-only open of a database that
has never had a writer reports that no identity exists yet. C08 keys its
checkpoints by this ID; see [synchronization](synchronization.md#identities).

## Revision marks

`MarkCurrentRevision()` returns a mark for the current revision: the revision
and a random token, stored in the additive `HistoryRevisionMark` table. A
revision that is already marked returns its existing mark, so the table grows by
at most one row per marked revision. `ContainsRevisionMark(mark)` reports
whether the database still has that exact mark.

A file contains a mark only if it descends from the state in which the mark was
recorded, so it holds the same journal through that revision. A restored or
rolled-back copy that later reaches the same revision number, even with
identical journal entries, does not contain it. Copies of the file do, like the
database ID. A writer creates the table with the database ID, without changing
the schema version. Marks are not canonical history and are never exported.
C08 uses them to detect restored databases before reusing checkpoints.

## C08 responsibilities

C08 must durably associate cursors with the correct local database, retain
publication/consumption checkpoints, encode/transport selected history via
C15/C05, and advance publication checkpoints only after successful delivery.
Changes learned from remote imports are deliberately journaled whenever they
alter local canonical state. Replayed imports produce no revisions, preventing
echo loops without source-device suppression.

The journal currently has no retention, compaction, tombstones or entity
deletion API. No change cursor expires through cleanup. Any future journal
retention or canonical deletion needs an explicit baseline/tombstone contract
before pruning is safe.
