# History exchange format v1

C15 transfers a complete snapshot of the Companion's **canonical crafting
history** between computers without a storage provider. See
[CLI usage](cli.md#portable-history) for export and import. A bundle is not a
DuckDB database, a SavedVariables file, or a full Companion backup.

## ZIP container

A v1 `.alhistory` file is one ZIP archive (ZIP64 where needed) with exactly
these file entries. Directory entries are not needed:

```text
dimensions/characters.ndjson
dimensions/recipes.ndjson
dimensions/professions.ndjson
dimensions/items.ndjson
dimensions/expansions.ndjson
dimensions/reagent-slots.ndjson
observations/crafts.ndjson
observations/reagents.ndjson
observations/outputs.ndjson
observations/output-evidence.ndjson
observations/configuration-evidence.ndjson
observations/schematic-evidence.ndjson
manifest.json
```

Entries use Deflate or Store; normal and ZIP64 data descriptors are supported.
Extra fields other than required ZIP64 metadata, multi-disk ZIPs, encryption,
comments, special files, unknown/duplicate names, and bytes outside the ZIP
records are not part of this format. Archive paths are never extracted.

The writer writes the manifest last. It is one JSON object (up to 16 KiB) with `format`
(`"ArtisanLogbookHistory"`), `version` (`1`) and `datasets` (one entry per NDJSON
file, not including the manifest). Each dataset object has `path`,
`recordCount` (i64), `uncompressedLength` (i64, bytes), and `sha256` (64 lowercase
hex digits). Counts and lengths may be zero. SHA-256 covers the exact
uncompressed bytes, including every terminator. SHA-256 and ZIP CRC detect
damage; they do **not** authenticate the sender. Archives are not encrypted
and may contain private character, session, and source evidence.

## Payload

JSON uses RFC 8259 UTF-8 without a BOM. Each NDJSON line contains one object and
ends in LF, including the final line. An empty dataset has zero bytes. Every
listed property is required, case-sensitive, and occurs exactly once. `?` means
the value can be JSON `null`, not omitted; arrays cannot contain null elements.
Readers reject unknown members, duplicate members, unsupported enum values and
malformed data.

```text
Game      { project: i32, progressionTrack: string? }
Identity  { origin: string, observation: string }

Craft     { identity: Identity, game: Game, recordedAt: timestamp, recipeId: i32?, characterKey: string,
            professionId: i32?, professionExpansionKey: string?, concentrationSpent: i32?, ingenuityRefund: i32?,
            concentrationCurrencyId: i32?, hasIngenuityProc: bool?, hasResourcefulnessProc: bool?,
            multicraftBonus: i32?, reagentsObserved: bool, outputsObserved: bool, provenance: Provenance?,
            inputsComplete: bool?, resourcefulnessComplete: bool?, outputsComplete: bool?,
            outputEvidenceObserved: bool, configurationEvidenceObserved: bool, schematicEvidenceObserved: bool }
Association<T> { identity: Identity, value: T }
Provenance { sourceId: string, localCraftId: i64?, gameOperationId: i64?,
             localRequestId: i64?, sourceSessionId: string?, resourcefulnessEvidence: string? }
Reagent   { itemId: i32, allocatedQuantity: i64?, returnedQuantity: decimal?, role: Role? }
Output    { itemId: i32, quality: i32?, quantity: i64? }
OutputEvidence { sourceId: string, callbacks: Callback[], complete: bool? }
Callback  { output: Output, observedAt: timestamp, measurements: Measurements, returns: Reagent[],
            itemLevel: i32?, quantityAmbiguous: bool, legacyCraftId: i64? }
Measurements { multicraftBonus: i32?, concentrationSpent: i32?, concentrationCurrencyId: i32?,
               hasIngenuityProc: bool?, ingenuityRefund: i32? }
Configuration { sourceId: string, localKey: i64?, payload: string }
Schematic     { sourceId: string, payload: string }

Character  { game: Game, key: string, name: string?, classFile: string? }
Recipe     { game: Game, id: i32, name: string?, professionId: i32?, professionExpansionKey: string?, maxQuality: i32? }
Profession { game: Game, id: i32, name: string?, parentId: i32? }
Item       { game: Game, id: i32, name: string?, quality: i32? }
Expansion  { game: Game, key: string, name: string? }
Slot       { game: Game, recipeId: i32, dataSlotType: SlotType?, dataSlotIndex: i32, slotIndex: i32?,
             reagentType: Role?, isRequired: bool?, requiredQuantity: i32?, candidateItemIds: i32[]? }
```

The six dimension datasets contain `Character`, `Recipe`, `Profession`, `Item`,
`Expansion` and `Slot` rows, respectively. `observations/crafts.ndjson`
contains `Craft` rows. The other five observation datasets contain
`Association<Reagent>`, `Association<Output>`, `Association<OutputEvidence>`,
`Association<Configuration>` and `Association<Schematic>` rows, respectively.

- `i32` and `i64` are signed JSON integer tokens of the stated bit width. Use
  an integer-aware JSON reader; `i64` is not limited to IEEE-754 safe integers.
- `decimal` is a JSON string containing an exact base-ten value representable
  by a 96-bit integer coefficient and a scale of 0–28. Write it without
  exponents, leading plus, unnecessary leading or trailing zeros, or a
  decimal point for integral values (e.g. `"0"`, `"2.125"`).
- `timestamp` is a JSON string `yyyy-MM-ddTHH:mm:ss.fffffff±HH:mm`, using the
  Gregorian calendar with seven fractional digits and a numeric offset,
  including `+00:00` for UTC. Both precision and recorded offset are retained.
- `Role` is one of `modifying`, `basic`, `finishing`, `automatic`. `SlotType` is
  `reagent` or `modifiedReagent`. `Game.project` is any positive Blizzard
  project ID, including values not yet named by Companion. The optional
  progression track is case-sensitive and distinct from profession expansion.
- Identities are exact opaque strings, including future source-assigned
  observation IDs. Local request, session, craft and operation IDs are source
  evidence, not portable identity keys. Canonical dimension keys are scoped
  by `Game`. Dimension metadata is optional; a standalone subset may refer
  to a valid dimension identity without supplying its catalog row. Every
  observation association must resolve to a craft **in the archive**.
- A craft's `*Observed` flag is `false` for an unknown collection, which
  must have no associated rows, and `true` for a known collection, which may
  have zero rows for reagents and outputs. Present attached evidence
  collections must contain evidence under the canonical model's validation
  rules. A zero measurement and an observed `false` are distinct
  from unknown (`null`). A `false` completeness flag reports known
  incomplete coverage, independently of collection presence. Callbacks within
  one evidence record retain their original order. Configuration and schematic
  payloads remain opaque, non-executable evidence.

Crafts sort strictly by `(origin, observation)`, and their associations are
grouped in the same craft identity order. Dimensions sort strictly by
`(project, progressionTrack)` and then by their grain (character/expansion key,
numeric ID, or `recipeId, dataSlotType, dataSlotIndex` for slots). Strings use
UTF-8 byte order, null sorts first, and slot types sort `reagent` before
`modifiedReagent`. This required order allows detection of duplicate identities
and dangling associations with bounded lookahead. Reagents and callback
returns are written by item ID, outputs by item ID then quality, and slot
candidates by item ID. No export timestamp or database key is included.
Readers do not need to reproduce JSON member order, whitespace, order within
unordered evidence groups, or the writer's compressed bytes.

## Compatibility, validation and scope

The development-only v1 Brotli bundles are incompatible. Re-export from the
original history database with the current Companion. Unknown versions are
rejected, not partially interpreted.

Export uses one read-only DuckDB snapshot for all datasets. Rows are written
directly to compressed entries in a temporary archive beside the destination.
After finalizing and flushing the ZIP, export atomically renames it into place.
Import stages a private copy of the compressed archive in the system temporary
directory, never extracts datasets, and verifies all content and associations
before opening the destination. C07 then replays verified rows through one C03
transaction using C01/C02 validation and reconciliation. A late conflict or
cancellation before commit rolls back the entire import, including dimensions.
Reimports are idempotent and can enrich unknown facts. The source is not rewritten.

There is no aggregate archive byte or row limit. Each NDJSON record may contain
up to 128 MiB of UTF-8 JSON, excluding its LF. Export enforces this limit while
serializing, including string escaping, without allocating a complete encoded
record. Companion holds stream buffers and one craft and its associated rows
when reconstructing observations; DuckDB
has its own query, index, transaction and spill storage requirements. Allow
space for the compressed temporary copy on import, and for database growth,
DuckDB temporary files and transaction storage. ZIP64 and filesystem/platform
limits still apply. The ordered row codec also accepts subsets for future
synchronization; transport, change selection, and checkpoints are not included.

For [native capture lineage](../addon/storage.md#capture-lineage-and-copied-ledgers)
introduced in [#95](https://github.com/Kralizek/ArtisanLogbook/pull/95), shared
crafts retain their identities when a ledger is copied. Different capture
sessions or observation stamps remain distinct even when local craft IDs and
other recorded facts match. If the full canonical identity itself is reused
with indistinguishable evidence, exchange cannot distinguish that from replay.

**Legacy identity limitation:** independently recorded copies of a legacy
SavedVariables ledger can reuse an origin and local observation ID. Detectable
contradictions are reported; if the facts are identical or compatible, those
copies may be indistinguishable from replay or enrichment. C15 faithfully
preserves identities and cannot repair legacy collisions or recover missing
crafts. Keep independent originals and use separate databases when lineage is
uncertain. Native capture identities do not retroactively resolve ambiguity
in legacy data.

Bundles exclude SavedVariables, addon rollups (including aggregate-only
periods), Companion configuration, monitoring checkpoints, and SQLite
application state (saved investigations, pins, hidden items, preferences).
Application-state portability needs a separate, versioned transfer and merge
policy; a history bundle alone is not an application backup.
