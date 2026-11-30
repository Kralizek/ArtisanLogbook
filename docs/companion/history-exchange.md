# History exchange format v1

C15 transfers a complete snapshot of the Companion's **canonical crafting
history** between computers without a storage provider. See
[CLI usage](cli.md#portable-history) for export and import. A bundle is not a
DuckDB database, a SavedVariables file, or a full Companion backup.

## Binary envelope

A v1 `.alhistory` file is exactly the following header followed by one
[Brotli](https://www.rfc-editor.org/rfc/rfc7932) stream. There is no padding,
archive directory, filename, or trailing data.

| Offset | Bytes | Value |
|---:|---:|---|
| 0 | 9 | ASCII `ALHISTORY` |
| 9 | 1 | Format version, `0x01` |
| 10 | 4 | Uncompressed payload byte count, unsigned little endian, at most 64 MiB |
| 14 | 4 | Compressed stream byte count, unsigned little endian, at most 65 MiB |
| 18 | 32 | Raw SHA-256 digest of the exact uncompressed payload bytes |
| 50 | variable | Brotli stream, ending at EOF |

MiB is 1,048,576 bytes; both lengths have a minimum of **one byte**. The reader
requires exact compressed consumption and decompressed length, and verifies the
digest before parsing. SHA-256 detects damage; it does **not** authenticate the
sender. Bundles are not encrypted and may include private character, session,
and source evidence. Transfer only to recipients you trust.

## Payload

The payload is RFC 8259 UTF-8 JSON, without a BOM. Every listed property is
required, case-sensitive, and occurs exactly once. `?` means the value can be
JSON `null`, not omitted; arrays cannot contain null elements. Readers reject
unknown members, duplicate members, unsupported enum values and malformed data.

```text
History   { crafts: Craft[], dimensions: Dimensions }
Game      { project: i32, progressionTrack: string? }
Identity  { origin: string, observation: string }

Craft     { identity: Identity, game: Game, recordedAt: timestamp, recipeId: i32?, characterKey: string,
            professionId: i32?, professionExpansionKey: string?, concentrationSpent: i32?, ingenuityRefund: i32?,
            concentrationCurrencyId: i32?, hasIngenuityProc: bool?, hasResourcefulnessProc: bool?,
            multicraftBonus: i32?, reagents: Reagent[]?, outputs: Output[]?, provenance: Provenance?,
            inputsComplete: bool?, resourcefulnessComplete: bool?, outputsComplete: bool?,
            outputEvidence: OutputEvidence[]?, configurationEvidence: Configuration[]?,
            recipeSchematicEvidence: Schematic[]? }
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

Dimensions { characters: Character[], recipes: Recipe[], professions: Profession[],
             items: Item[], expansions: Expansion[], recipeReagentSlots: Slot[] }
Character  { game: Game, key: string, name: string?, classFile: string? }
Recipe     { game: Game, id: i32, name: string?, professionId: i32?, professionExpansionKey: string?, maxQuality: i32? }
Profession { game: Game, id: i32, name: string?, parentId: i32? }
Item       { game: Game, id: i32, name: string?, quality: i32? }
Expansion  { game: Game, key: string, name: string? }
Slot       { game: Game, recipeId: i32, dataSlotType: SlotType?, dataSlotIndex: i32, slotIndex: i32?,
             reagentType: Role?, isRequired: bool?, requiredQuantity: i32?, candidateItemIds: i32[]? }
```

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
  by `Game`; missing display metadata is permitted.
- `null` represents unknown or unobserved evidence. An empty observed
  collection (`[]`), a zero measurement, and an observed `false` are known
  values. A `false` completeness flag reports known incomplete coverage;
  `null` reports unknown completeness. Callback arrays retain callback order.
  Configuration and schematic payloads are opaque strings, not executable
  content, and never promoted to canonical measurements by C15.

The Companion writer emits compact JSON in the member order above with
invariant scalar formatting and standard System.Text.Json escaping. Crafts
sort by `(origin, observation)`; dimensions sort by `(project, progressionTrack)`
and then their grain (character/expansion key, numeric ID, or
`recipeId, dataSlotType, dataSlotIndex` for slots). Reagents and callback returns
sort by item ID, outputs by item ID then quality, and slot candidates by item
ID. Attached evidence collections sort by the ordinal text of each encoded
object. Strings use ordinal UTF-16 code unit order, with null before non-null.
There is no export timestamp or database-generated key. Readers need not
reproduce the writer's whitespace, escaping, object member order, order of
unordered collections, or Brotli compressed bytes.

## Compatibility, validation and scope

Companion v1 reads exactly the v1 envelope and schema. An incompatible schema
or envelope change requires a new version and an explicit reader; unknown
versions are rejected, not partially interpreted. The v1 implementation
materializes the snapshot in memory and does not provide incremental export,
chunking, sync checkpoints, or network transport.

After decoding, C07 ingests through C03's existing transaction and C01/C02
validation and reconciliation. The original bundle is not rewritten. Replaying a
bundle does not duplicate crafts. Compatible unknown facts can be enriched;
duplicate identities within a bundle and contradictory known facts across
histories are rejected without committing any part of the batch.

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
